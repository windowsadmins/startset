using System.Text.Json;
using System.Text.Json.Serialization;
using StartSet.Core.Constants;
using StartSet.Core.Enums;
using StartSet.Core.Models;
using StartSet.Infrastructure.Logging;

namespace StartSet.Infrastructure.Tracking;

/// <summary>
/// Service for tracking run-once script executions.
/// Uses JSON for persistence (easy to inspect and modify).
/// </summary>
public class RunOnceTracker
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _filePath;
    private RunOnceData _data;
    private readonly object _lock = new();

    // Records written under earlier keys: read, and cleared, but never added to.
    private readonly List<(RunOnceTracker Tracker, string? PayloadType)> _earlier = [];

    /// <summary>
    /// The tracker for one payload type and account.
    /// </summary>
    /// <remarks>
    /// A per-user record is keyed by the account's SID, or by its short name when no SID
    /// could be read. Records kept under any name the account is known by, and
    /// login-privileged-once records kept for the whole machine, still count.
    /// </remarks>
    /// <param name="payloadType">A run-once payload type.</param>
    /// <param name="user">The account, or null to track for the machine.</param>
    /// <param name="directory">Overrides the folder the records are in; tests use it.</param>
    public static RunOnceTracker For(PayloadType payloadType, UserIdentity? user, string? directory = null)
    {
        string PathOf(string? key)
        {
            var path = Paths.GetRunOnceFilePath(key);
            return directory is null ? path : Path.Combine(directory, Path.GetFileName(path));
        }

        var perUser = payloadType is PayloadType.LoginOnce or PayloadType.LoginPrivilegedOnce;
        var names = (user?.Names ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .SelectMany(n => new[] { n, n[(n.LastIndexOf('\\') + 1)..] })
            .Where(n => n.Length > 0 && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var key = !string.IsNullOrWhiteSpace(user?.Sid)
            ? user.Sid
            : (names.FirstOrDefault(n => !n.Contains('@')) ?? names.FirstOrDefault())?.ToLowerInvariant();

        if (!perUser || key is null)
            return new RunOnceTracker(PathOf(null), isCustomPath: true);

        // Kept apart from login-once so a script of the same name in both is two records.
        var prefix = payloadType == PayloadType.LoginPrivilegedOnce ? "privileged-" : "";
        var tracker = new RunOnceTracker(PathOf(prefix + key), isCustomPath: true);

        foreach (var name in names.Where(n => !string.Equals(n, key, StringComparison.OrdinalIgnoreCase)))
            tracker._earlier.Add((new RunOnceTracker(PathOf(prefix + name), isCustomPath: true), null));

        if (payloadType == PayloadType.LoginPrivilegedOnce)
            tracker._earlier.Add((new RunOnceTracker(PathOf(null), isCustomPath: true), payloadType.ToString()));

        return tracker;
    }

    /// <summary>
    /// Creates a run-once tracker for the specified user.
    /// </summary>
    /// <param name="username">Username (null for system-wide tracking)</param>
    public RunOnceTracker(string? username = null)
    {
        _filePath = Paths.GetRunOnceFilePath(username);
        _data = LoadData();
    }

    /// <summary>
    /// Creates a run-once tracker with a custom file path.
    /// </summary>
    /// <param name="filePath">Full path to the tracking file</param>
    /// <param name="isCustomPath">Must be true (to differentiate from username constructor)</param>
    public RunOnceTracker(string filePath, bool isCustomPath)
    {
        if (!isCustomPath) throw new ArgumentException("Use constructor with just username for standard paths");
        _filePath = filePath;
        _data = LoadData();
    }

    /// <summary>
    /// Checks if a script has already been executed.
    /// </summary>
    /// <param name="scriptPath">Path to the script</param>
    /// <param name="currentChecksum">Optional current checksum to check for changes</param>
    /// <returns>True if already executed (and unchanged if checksum provided)</returns>
    public bool HasExecuted(string scriptPath, string? currentChecksum = null)
    {
        lock (_lock)
        {
            var key = GetKey(scriptPath);
            if (!_data.Entries.TryGetValue(key, out var entry))
            {
                return _earlier.Any(e => e.Tracker._data.Entries.TryGetValue(key, out var old) &&
                    old.Success &&
                    (e.PayloadType is null || old.PayloadType == e.PayloadType) &&
                    (currentChecksum == null || string.Equals(old.Checksum, currentChecksum, StringComparison.OrdinalIgnoreCase)));
            }

            // If checksum provided, verify script hasn't changed
            if (currentChecksum != null && !string.Equals(entry.Checksum, currentChecksum, StringComparison.OrdinalIgnoreCase))
            {
                StartSetLogger.Information("Script {Script} has changed since last execution, will re-run", scriptPath);
                return false;
            }

            return entry.Success;
        }
    }

    /// <summary>
    /// Whether <paramref name="entry"/> still has to run a script that is on record.
    /// </summary>
    public bool OverrideIsPending(string scriptPath, OverrideEntry entry)
    {
        lock (_lock)
        {
            var key = GetKey(scriptPath);
            if (!_data.Entries.TryGetValue(key, out var record))
            {
                record = _earlier
                    .Select(e => e.Tracker._data.Entries.GetValueOrDefault(key))
                    .FirstOrDefault(old => old is not null);
            }

            return record is null ||
                (record.Override != entry.Text && (entry.Since is null || record.ExecutedAt < entry.Since));
        }
    }

    /// <summary>
    /// Records a script execution.
    /// </summary>
    /// <param name="result">The run.</param>
    /// <param name="appliedOverride">The override this run satisfies, so it does not apply again.</param>
    public void RecordExecution(ExecutionResult result, string? appliedOverride = null)
    {
        lock (_lock)
        {
            var key = GetKey(result.Script.FilePath);

            _data.Entries[key] = new RunOnceEntry
            {
                ScriptPath = result.Script.FilePath,
                Checksum = result.Script.Checksum ?? "",
                ExecutedAt = result.StartTime,
                PayloadType = result.Script.PayloadType.ToString(),
                ExitCode = result.ExitCode ?? -1,
                Success = result.IsSuccess,
                Username = Environment.UserName,
                Notes = result.ErrorMessage,
                Override = appliedOverride
            };

            _data.LastModified = DateTimeOffset.UtcNow;
            SaveData();
        }
    }

    /// <summary>
    /// Manually marks a script as executed.
    /// </summary>
    public void MarkAsExecuted(string scriptPath, string checksum, string payloadType)
    {
        lock (_lock)
        {
            var key = GetKey(scriptPath);

            _data.Entries[key] = new RunOnceEntry
            {
                ScriptPath = scriptPath,
                Checksum = checksum,
                ExecutedAt = DateTimeOffset.UtcNow,
                PayloadType = payloadType,
                ExitCode = 0,
                Success = true,
                Username = Environment.UserName,
                Notes = "Manually marked as executed"
            };

            _data.LastModified = DateTimeOffset.UtcNow;
            SaveData();
        }
    }

    /// <summary>
    /// Removes a script from the run-once tracking.
    /// </summary>
    public bool ClearExecution(string scriptPath)
    {
        lock (_lock)
        {
            var key = GetKey(scriptPath);
            var cleared = false;
            RunOnceEntry? shared = null;
            foreach (var (tracker, payloadType) in _earlier)
            {
                if (!tracker._data.Entries.TryGetValue(key, out var old))
                    continue;
                if (payloadType is null)
                    cleared |= tracker.ClearExecution(scriptPath);
                else if (old.PayloadType == payloadType && old.Success)
                    shared = old;
            }

            // A record kept for the whole machine still stands for every other account,
            // so this one is marked as not run rather than the shared record removed.
            if (shared is not null && (!_data.Entries.TryGetValue(key, out var own) || own.Success))
            {
                _data.Entries[key] = new RunOnceEntry
                {
                    ScriptPath = shared.ScriptPath,
                    Checksum = shared.Checksum,
                    ExecutedAt = shared.ExecutedAt,
                    PayloadType = shared.PayloadType,
                    Success = false,
                    Notes = "Cleared"
                };
                _data.LastModified = DateTimeOffset.UtcNow;
                SaveData();
                return true;
            }

            if (_data.Entries.Remove(key))
            {
                _data.LastModified = DateTimeOffset.UtcNow;
                SaveData();
                cleared = true;
            }
            return cleared;
        }
    }

    /// <summary>
    /// Clears all run-once tracking data.
    /// </summary>
    public void ClearAll()
    {
        lock (_lock)
        {
            _data = new RunOnceData();
            SaveData();
        }
    }

    /// <summary>
    /// Gets all tracked executions.
    /// </summary>
    public IReadOnlyDictionary<string, RunOnceEntry> GetAllExecutions()
    {
        lock (_lock)
        {
            return _data.Entries.AsReadOnly();
        }
    }

    /// <summary>
    /// Gets the count of tracked executions.
    /// </summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _data.Entries.Count;
            }
        }
    }

    /// <summary>
    /// Reloads data from disk.
    /// </summary>
    public void Reload()
    {
        lock (_lock)
        {
            _data = LoadData();
        }
    }

    private RunOnceData LoadData()
    {
        if (!File.Exists(_filePath))
            return new RunOnceData();

        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<RunOnceData>(json, _jsonOptions) ?? new RunOnceData();
        }
        catch (Exception ex)
        {
            StartSetLogger.Warning("Failed to load run-once data from {Path}, starting fresh: {Error}", _filePath, ex.Message);
            return new RunOnceData();
        }
    }

    private void SaveData()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(_data, _jsonOptions);
            File.WriteAllText(_filePath, json);
        }
        catch (Exception ex)
        {
            StartSetLogger.Error(ex, "Failed to save run-once data to {Path}", _filePath);
        }
    }

    private static string GetKey(string scriptPath)
    {
        // Use filename as key (allows moving scripts between directories)
        return Path.GetFileName(scriptPath).ToLowerInvariant();
    }
}

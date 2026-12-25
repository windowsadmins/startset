using StartSet.Core.Constants;
using StartSet.Engine.Native;
using StartSet.Core.Enums;
using StartSet.Core.Models;
using StartSet.Engine.Interfaces;
using StartSet.Engine.Processors;
using StartSet.Infrastructure.Configuration;
using StartSet.Infrastructure.Logging;
using StartSet.Infrastructure.Network;
using StartSet.Infrastructure.Security;
using StartSet.Infrastructure.Tracking;
using StartSet.Infrastructure.Validation;

namespace StartSet.Engine;

/// <summary>
/// Main execution engine for StartSet.
/// Coordinates script discovery, validation, and execution.
/// </summary>
public class ExecutionEngine
{
    /// <summary>Per-stream ceiling on payload output folded into the session log.</summary>
    private const int MaxOutputLinesPerStream = 500;

    private readonly PreferencesService _preferencesService;
    private readonly ChecksumService _checksumService;
    private readonly Func<string, TrustResult> _payloadTrust;
    private readonly NetworkMonitor _networkMonitor;
    private readonly List<IScriptProcessor> _processors;
    private readonly string? _payloadRoot;
    private readonly string? _runOnceDirectory;

    /// <param name="payloadRoot">
    /// Overrides the root the payload directories are read from. Null -- the
    /// default, and what the service and CLI use -- means the installed location
    /// under ProgramData.
    ///
    /// This exists so tests can point the engine at a directory they control.
    /// Without it any test that exercises discovery reads the live payload
    /// directories of whatever machine it runs on, and "assert nothing ran" holds
    /// only on a machine with nothing installed. On a managed machine, or a
    /// workstation with StartSet on it, such a test executes real login payloads
    /// for effect before failing its assertion.
    /// </param>
    /// <param name="payloadTrust">
    /// Decides whether a payload file may run. Null -- the default -- is
    /// <see cref="FileTrust.CheckFile"/> against the data root: a payload a
    /// non-administrator could write is skipped. Tests whose payloads they wrote
    /// themselves pass their own.
    /// </param>
    public ExecutionEngine(
        PreferencesService preferencesService,
        string? payloadRoot = null,
        Func<string, TrustResult>? payloadTrust = null,
        string? runOnceDirectory = null)
    {
        _runOnceDirectory = runOnceDirectory;
        _preferencesService = preferencesService;
        _payloadRoot = payloadRoot;
        _checksumService = new ChecksumService();
        _payloadTrust = payloadTrust ?? DefaultPayloadTrust;
        _networkMonitor = new NetworkMonitor(_preferencesService.Preferences.NetworkTimeout);

        // Register all processors
        _processors =
        [
            new PowerShellProcessor(),
            new BatchProcessor(),
            new ExecutableProcessor(),
            new PackageProcessor()
        ];
    }

    private static readonly bool RunningAsSystem = FileTrust.IsRunningAsSystem();

    /// <summary>
    /// The installed rule: the folder chain up to the data root must be locked, and as
    /// SYSTEM an individually owned payload is first given to Administrators.
    /// </summary>
    private static TrustResult DefaultPayloadTrust(string path) =>
        FileTrust.CheckFile(path, Paths.ScriptRoot, normalizeOwner: RunningAsSystem);

    /// <summary>
    /// Executes all scripts for the specified payload types.
    /// </summary>
    /// <param name="payloadTypes">Payload types to execute</param>
    /// <param name="username">The signing-in user, checked against ignored_users; null skips that check.</param>
    /// <param name="waitForNetwork">Whether to wait for network connectivity</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="sessionId">Desktop session that triggered this batch; null selects the console.</param>
    /// <param name="sessionUserName">The name the desktop session reports for the same user, when it can differ from <paramref name="username"/>.</param>
    /// <param name="user">The same account with its SID and other names; keys the run-once records.</param>
    /// <returns>List of execution results</returns>
    public async Task<List<ExecutionResult>> ExecuteAsync(
        PayloadType[] payloadTypes,
        string? username = null,
        bool? waitForNetwork = null,
        CancellationToken cancellationToken = default,
        int? sessionId = null,
        string? sessionUserName = null,
        UserIdentity? user = null)
    {
        var results = new List<ExecutionResult>();
        var prefs = _preferencesService.Preferences;

        var names = new[] { username, sessionUserName }.Concat(user?.Names ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToArray();
        var identity = names.Length == 0 && user?.Sid is null ? null : new UserIdentity(user?.Sid, names);

        // Check if user is in ignored list (for user-context payload types)
        // ignored_users is about sign-ins; an on-demand run was asked for.
        var onDemandOnly = payloadTypes.All(t => t is PayloadType.OnDemand or PayloadType.OnDemandPrivileged);
        if (!onDemandOnly && !string.IsNullOrEmpty(username) && IsUserIgnored(prefs, names))
        {
            StartSetLogger.Information("User {Username} is in ignored_users list, skipping execution", username);
            return results;
        }

        StartSetLogger.Information("Starting execution for payload types: {Types}",
            string.Join(", ", payloadTypes.Select(p => p.ToString())));

        if (prefs.ParallelExecution)
        {
            StartSetLogger.Warning("parallel_execution is enabled but not yet implemented — scripts will run sequentially");
        }

        // Ensure directories exist
        EnsureDirectories();

        // Wait for network if required
        if (waitForNetwork ?? prefs.WaitForNetwork)
        {
            var networkAvailable = await _networkMonitor.WaitForNetworkAsync(cancellationToken);
            if (!networkAvailable && !prefs.IgnoreNetworkFailure)
            {
                StartSetLogger.Warning("Network not available, aborting execution");
                return results;
            }
        }

        // Execute each payload type
        foreach (var payloadType in payloadTypes)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            var payloadResults = await ExecutePayloadTypeAsync(payloadType, identity, cancellationToken, sessionId);
            results.AddRange(payloadResults);
        }

        // Summary logging
        var succeeded = results.Count(r => r.Status == ExecutionStatus.Success);
        var failed = results.Count(r => r.Status == ExecutionStatus.Failed);
        var skipped = results.Count(r => r.Status == ExecutionStatus.Skipped);
        var deferred = results.Count(r => r.Status == ExecutionStatus.Deferred);
        var refused = results.Count(r => r.Status == ExecutionStatus.SignatureRejected);

        StartSetLogger.Information(
            "Execution complete: {Succeeded} succeeded, {Failed} failed, {Skipped} skipped, {Deferred} deferred, {Refused} refused (signature)",
            succeeded, failed, skipped, deferred, refused);

        // Say it twice, and plainly. A deferral means user-visible work did not
        // happen, and it is the line someone reading a log after a complaint
        // needs to find.
        if (deferred > 0)
        {
            StartSetLogger.Warning(
                "{Deferred} payload(s) did not run because the target user's session could not be reached. " +
                "Their settings have NOT been applied.",
                deferred);
        }

        return results;
    }

    /// <summary>
    /// The directory a payload type is read from, honouring a test-supplied root.
    /// </summary>
    private string ResolvePayloadDirectory(PayloadType payloadType)
    {
        var installed = payloadType.GetDirectoryPath();
        if (_payloadRoot is null)
            return installed;

        // Keep the leaf ("login-every", "boot-once", ...) so a test root has the
        // same shape as the real one and payload-type routing is exercised too.
        var leaf = Path.GetFileName(installed);
        return Path.Combine(_payloadRoot, leaf);
    }

    /// <summary>
    /// Executes all scripts for a specific payload type.
    /// </summary>
    private async Task<List<ExecutionResult>> ExecutePayloadTypeAsync(
        PayloadType payloadType,
        UserIdentity? user,
        CancellationToken cancellationToken,
        int? targetSessionId)
    {
        var results = new List<ExecutionResult>();
        var prefs = _preferencesService.Preferences;
        var directory = ResolvePayloadDirectory(payloadType);

        StartSetLogger.Debug("Processing payload type: {Type} in {Directory}", payloadType, directory);

        if (!Directory.Exists(directory))
        {
            StartSetLogger.Debug("Directory does not exist: {Directory}", directory);
            return results;
        }

        // Discover scripts
        var scripts = DiscoverScripts(directory, payloadType);
        if (scripts.Count == 0)
        {
            StartSetLogger.Debug("No scripts found in {Directory}", directory);
            return results;
        }

        StartSetLogger.Information("Found {Count} scripts in {Directory}", scripts.Count, directory);

        // Get run-once tracker
        var runOnceTracker = payloadType.IsRunOnce()
            ? RunOnceTracker.For(payloadType, user, _runOnceDirectory)
            : null;

        // Filter already-executed scripts (respecting overrides). As in outset, a script
        // on record stays done however its content changes; only an override runs it
        // again. boot-once records are no longer written: one left by an earlier version
        // still holds for the file it was made for.
        var appliedOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (runOnceTracker != null)
        {
            foreach (var script in scripts)
            {
                var entry = OverrideEntry.For(prefs.Overrides, payloadType, script.FileName);
                if (entry is not null)
                    appliedOverrides[script.FilePath] = entry.Text;

                var checksum = payloadType == PayloadType.BootOnce ? script.Checksum : null;
                if (!runOnceTracker.HasExecuted(script.FilePath, checksum))
                    continue;

                if (entry is not null && runOnceTracker.OverrideIsPending(script.FilePath, entry))
                {
                    StartSetLogger.Information("Script {Script} is in overrides list, will re-run", script.FileName);
                    continue;
                }

                script.AlreadyExecuted = true;
                script.ShouldSkip = true;
                script.SkipReason = "Already executed (run-once)";
            }
        }

        // Execute scripts.
        //
        // Payloads that run in a signed-in session get the much tighter
        // LoginScriptTimeout. Someone is waiting at the machine, and because
        // payloads run sequentially anything one payload blocks on blocks every
        // payload behind it -- so the cost of a hung script is the whole desktop,
        // not one setting. ScriptTimeout's hour is for boot and privileged work
        // that legitimately takes a while and that nobody is watching.
        var timeout = payloadType.IsUserContext()
            ? TimeSpan.FromSeconds(prefs.LoginScriptTimeout)
            : TimeSpan.FromSeconds(prefs.ScriptTimeout);

        // A per-script timeout bounds one payload; it does not bound the batch.
        // Twelve payloads each burning their own timeout is still an unusable
        // desktop for as long as they take, and the person standing at the machine
        // cannot tell that from the hang it replaced. So the batch gets a deadline
        // of its own, and when it is spent the rest of the batch is abandoned and
        // the session released.
        //
        // The abandoned payloads are recorded by name rather than simply left out.
        // "Nothing was logged" is precisely how this class of failure hid for so
        // long, and a payload that did not run should say so.
        // Session the payloads will run in. Used to confirm the desktop is up
        // before each one. Resolve the console only for callers without a target.
        var sessionId = payloadType.IsUserContext()
            ? targetSessionId ?? ShellReadiness.GetActiveConsoleSessionId()
            : (int?)null;

        var batchDeadline = payloadType.IsUserContext()
            ? DateTimeOffset.UtcNow.AddSeconds(prefs.LoginBatchBudget)
            : DateTimeOffset.MaxValue;

        var ordered = scripts.OrderBy(s => s.SortOrder).ToList();

        for (var index = 0; index < ordered.Count; index++)
        {
            var script = ordered[index];

            if (cancellationToken.IsCancellationRequested)
                break;

            if (DateTimeOffset.UtcNow >= batchDeadline && !script.ShouldSkip && script.SignatureRejection is null)
            {
                var remaining = ordered.Skip(index).Where(s => !s.ShouldSkip && s.SignatureRejection is null).ToList();

                StartSetLogger.Warning(
                    "Login batch budget of {Budget}s is spent. Abandoning {Count} payload(s) so the session is not held any longer: {Names}. They run again at the next logon.",
                    prefs.LoginBatchBudget, remaining.Count,
                    string.Join(", ", remaining.Select(s => s.FileName)));

                foreach (var skipped in remaining)
                {
                    var deferred = ExecutionResult.Deferred(skipped,
                        $"Not run: the login batch budget of {prefs.LoginBatchBudget}s was already spent by earlier payloads");
                    results.Add(deferred);
                    StartSetLogger.Session?.RecordPayloadOutcome(skipped, deferred);
                }

                break;
            }

            ExecutionResult result;

            if (script.SignatureRejection is not null)
            {
                // Ahead of every skip: a refused payload must report as refused, not as
                // "already ran" or anything else that reads as fine.
                result = ExecutionResult.SignatureRejected(script, script.SignatureRejection);
            }
            else if (script.ShouldSkip)
            {
                result = ExecutionResult.Skipped(script, script.SkipReason ?? "Unknown reason");
                StartSetLogger.Debug("Skipping script: {Script} - {Reason}", script.FileName, script.SkipReason ?? "Unknown");
            }
            else
            {
                // Re-check the desktop before EVERY user-context payload, not once
                // per batch.
                //
                // Several of these payloads restart Explorer as part of their job --
                // applying a taskbar layout, changing folder options, rebuilding the
                // Start menu. So the shell that was up when the batch began is torn
                // down partway through it, and the next payload in line meets no
                // shell at all. Measured on a lab workstation 2026-09-09: Explorer's
                // start time was twenty-nine minutes after boot, mid-batch, while
                // every payload behind it timed out in turn.
                //
                // Waiting once at the start of the batch does not survive that. The
                // check is a process lookup, so paying it per payload costs
                // nothing when the shell is healthy.
                if (payloadType.IsUserContext() && sessionId > 0)
                {
                    await ShellReadiness.WaitForDesktopAsync(
                        sessionId.Value,
                        TimeSpan.FromSeconds(prefs.ShellReadyTimeout),
                        TimeSpan.FromSeconds(prefs.ShellSettleDelay),
                        cancellationToken).ConfigureAwait(false);
                }

                result = await ExecuteScriptAsync(script, timeout, cancellationToken, sessionId);

                // Write per-script output log if enabled
                if (prefs.LogScriptOutput)
                {
                    EmitScriptOutput(script, result);
                }

                // Track run-once execution
                if (payloadType != PayloadType.BootOnce && runOnceTracker != null && result.IsSuccess)
                {
                    runOnceTracker.RecordExecution(result, appliedOverrides.GetValueOrDefault(script.FilePath));
                }

                // boot-once and on-demand scripts go once they have run, pass or fail.
                // One that never started, or was cut off by the service stopping, stays.
                if (payloadType.DeleteAfterExecution() && !cancellationToken.IsCancellationRequested &&
                    result.Status is ExecutionStatus.Success or ExecutionStatus.Failed or ExecutionStatus.Timeout)
                {
                    try
                    {
                        File.Delete(script.FilePath);
                        StartSetLogger.Information("Deleted {Type} script: {Script}", payloadType, script.FileName);
                    }
                    catch (Exception ex)
                    {
                        StartSetLogger.Warning("Failed to delete {Type} script {Script}: {Error}", payloadType, script.FileName, ex.Message);
                    }
                }
            }

            results.Add(result);
            StartSetLogger.Session?.RecordPayloadOutcome(script, result);
        }

        return results;
    }

    /// <summary>
    /// Discovers scripts in a directory.
    /// </summary>
    private List<ScriptPayload> DiscoverScripts(string directory, PayloadType payloadType)
    {
        var scripts = new List<ScriptPayload>();
        var prefs = _preferencesService.Preferences;
        var allowedExtensions = prefs.AllowedExtensions.Select(e => e.ToLowerInvariant()).ToHashSet();

        // Script signing is on when policy sets a key. A key that does not decode does not
        // turn signing off -- that would make a typo in policy, or a tampered value, an
        // off switch -- it refuses everything until the policy is fixed.
        var signingRequired = prefs.ManifestSigningKey is not null;
        var signingKey = signingRequired ? ScriptSigning.ParsePublicKey(prefs.ManifestSigningKey) : null;
        if (signingRequired && signingKey is null)
        {
            StartSetLogger.Error("Script signing is required but the ManifestSigningKey policy value is not a base64 Ed25519 public key. Every payload is refused until it is corrected");
        }

        try
        {
            var files = Directory.GetFiles(directory)
                .Where(f => allowedExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase);

            var sortOrder = 0;
            foreach (var filePath in files)
            {
                try
                {
                    var fileInfo = new FileInfo(filePath);
                    var script = new ScriptPayload
                    {
                        FilePath = filePath,
                        PayloadType = payloadType,
                        FileSize = fileInfo.Length,
                        LastModified = fileInfo.LastWriteTimeUtc,
                        SortOrder = sortOrder++
                    };

                    // Compute checksum
                    script.Checksum = ChecksumService.ComputeChecksum(filePath);

                    // Validate checksum if enabled
                    if (prefs.ChecksumValidation && !_checksumService.ValidateChecksum(filePath))
                    {
                        script.ShouldSkip = true;
                        script.SkipReason = "Checksum validation failed";
                    }

                    // Every payload type, not only the elevated ones: a user-context
                    // payload runs in whoever signs in next, so one a standard user
                    // could write is a way into every other user's session. Logged at
                    // warning so the reason is in the run log, not just the skip.
                    var trust = _payloadTrust(filePath);
                    if (!trust.IsTrusted)
                    {
                        script.ShouldSkip = true;
                        script.SkipReason = $"Not run: {trust.Reason}. Payloads must be writable only by Administrators and SYSTEM";
                        StartSetLogger.Warning("Skipping {Script}: {Reason}", script.FileName, script.SkipReason);
                    }

                    if (signingRequired)
                    {
                        var check = ScriptSigning.VerifyFile(filePath, signingKey);
                        if (!check.IsValid)
                        {
                            script.SignatureRejection = check.Describe();
                            StartSetLogger.Error("Refusing {Script}: {Reason}", filePath, script.SignatureRejection);
                        }
                        else
                        {
                            StartSetLogger.Debug("Signature verified for {Script}", script.FileName);
                        }
                    }

                    scripts.Add(script);
                }
                catch (Exception ex)
                {
                    StartSetLogger.Warning("Error loading script {FilePath}: {Error}", filePath, ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            StartSetLogger.Error(ex, "Error discovering scripts in {Directory}", directory);
        }

        return scripts;
    }

    /// <summary>
    /// Executes a single script.
    /// </summary>
    private async Task<ExecutionResult> ExecuteScriptAsync(
        ScriptPayload script,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        int? sessionId)
    {
        // Find appropriate processor
        var processor = _processors.FirstOrDefault(p => p.CanProcess(script));

        if (processor == null)
        {
            StartSetLogger.Warning("No processor found for script type: {Extension}", script.Extension);
            return new ExecutionResult
            {
                Script = script,
                Status = ExecutionStatus.UnsupportedType,
                ErrorMessage = $"No processor found for extension: {script.Extension}",
                StartTime = DateTimeOffset.UtcNow
            };
        }

        return await processor.ExecuteAsync(script, timeout, cancellationToken, sessionId);
    }

    /// <summary>
    /// Ensures all required directories exist.
    /// </summary>
    public static void EnsureDirectories()
    {
        foreach (var directory in Paths.AllPayloadDirectories)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                    StartSetLogger.Debug("Created directory: {Directory}", directory);
                }
            }
            catch (Exception ex)
            {
                StartSetLogger.Warning("Failed to create directory {Directory}: {Error}", directory, ex.Message);
            }
        }
    }

    /// <summary>
    /// Cleans up on-demand trigger files.
    /// </summary>
    public static void CleanupTriggerFiles()
    {
        var triggerFiles = new[]
        {
            Paths.TriggerOnDemand,
            Paths.TriggerOnDemandPrivileged,
            Paths.TriggerLogin,
            Paths.TriggerLoginPrivileged,
            Paths.TriggerCleanup
        };

        foreach (var triggerFile in triggerFiles.SelectMany(TriggerFiles.LocationsOf))
        {
            try
            {
                if (File.Exists(triggerFile))
                {
                    File.Delete(triggerFile);
                    StartSetLogger.Debug("Deleted trigger file: {File}", triggerFile);
                }
            }
            catch (Exception ex)
            {
                StartSetLogger.Warning("Failed to delete trigger file {File}: {Error}", triggerFile, ex.Message);
            }
        }
    }

    /// <summary>
    /// Emits script stdout/stderr into the session log, then records the structured
    /// execution event.
    /// </summary>
    /// <remarks>
    /// This used to write one sidecar file per script beside the session log. A payload
    /// runs as a child of this process, so its output is already in hand and never needed
    /// a file to carry it. Writing one split the record in two -- the session log said a
    /// script ran, a separate file said what it printed -- and when no session was
    /// attached the sidecar fell back to the log root, where nothing downstream reads it
    /// and only age could ever remove it. Output belongs in the session log, which is the
    /// record that gets collected.
    /// </remarks>
    private static void EmitScriptOutput(ScriptPayload script, ExecutionResult result)
    {
        var name = Path.GetFileNameWithoutExtension(script.FileName);

        foreach (var line in FormatOutputLines(name, "stdout", result.StandardOutput))
            StartSetLogger.Information("{Line}", line);

        foreach (var line in FormatOutputLines(name, "stderr", result.StandardError))
            StartSetLogger.Information("{Line}", line);

        // Log structured event to session logger
        var durationMs = result.StartTime != default
            ? (long?)(DateTimeOffset.UtcNow - result.StartTime).TotalMilliseconds
            : null;

        StartSetLogger.Session?.LogScriptExecution(
            script.FileName,
            script.PayloadType.ToString(),
            result.Status switch
            {
                ExecutionStatus.Success => "completed",
                ExecutionStatus.Deferred => "deferred",
                ExecutionStatus.Skipped => "skipped",
                ExecutionStatus.SignatureRejected => "refused",
                _ => "failed"
            },
            $"Exit code {result.ExitCode}",
            durationMs,
            result.ErrorMessage);
    }

    /// <summary>
    /// Splits one captured stream into the lines to record, capped so a runaway script
    /// cannot bury the rest of the session.
    /// </summary>
    /// <remarks>
    /// Pure so the splitting and the cap can be tested without a log sink.
    /// </remarks>
    internal static IReadOnlyList<string> FormatOutputLines(string scriptName, string stream, string? content)
    {
        var formatted = new List<string>();

        if (string.IsNullOrWhiteSpace(content))
            return formatted;

        var lines = content.Replace("\r\n", "\n").Split('\n');

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (formatted.Count == MaxOutputLinesPerStream)
            {
                formatted.Add($"[{scriptName}] {stream} | ... output truncated after {MaxOutputLinesPerStream} lines");
                break;
            }

            formatted.Add($"[{scriptName}] {stream} | {line.TrimEnd()}");
        }

        return formatted;
    }

    /// <summary>
    /// Checks if a user is in the ignored users list, under any of the names the user
    /// is known by.
    /// </summary>
    /// <remarks>
    /// A logon event names an Entra ID account by its UPN (user@domain) while the session
    /// reports a short name, so an entry in either form has to match. An entry that is a
    /// UPN never matches a different UPN.
    /// </remarks>
    private static bool IsUserIgnored(StartSetPreferences prefs, params string?[] names)
    {
        var known = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList();

        return prefs.IgnoredUsers.Any(entry =>
        {
            var user = entry.Trim();
            if (known.Contains(user, StringComparer.OrdinalIgnoreCase))
                return true;

            if (user.Contains('@') && known.Any(n => n.Contains('@')))
                return false;

            return known.Any(n => (IsQualified(user) != IsQualified(n)) &&
                string.Equals(LoginGate.AccountName(user), LoginGate.AccountName(n), StringComparison.OrdinalIgnoreCase));
        });
    }

    private static bool IsQualified(string name) => name.Contains('@') || name.Contains('\\');
}

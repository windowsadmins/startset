using System.Globalization;
using StartSet.Core.Enums;

namespace StartSet.Infrastructure.Tracking;

/// <summary>
/// One line of the overrides list: a file name, optionally under its payload folder, and
/// optionally the time it was added, as <c>login-privileged-once\setup.ps1|2026-01-31T08:00:00Z</c>.
/// </summary>
/// <remarks>
/// As in outset, an override runs a recorded script once more, and only when it is newer
/// than the record. A name on its own means login-once (or boot-once).
/// </remarks>
public sealed record OverrideEntry(string Text, string Key, DateTimeOffset? Since)
{
    private const string PrivilegedFolder = "login-privileged-once";

    /// <summary>The stored form of a script path or name, without a time.</summary>
    public static string KeyOf(string script)
    {
        var parts = script.Split('|')[0].Trim().Split('\\', '/');
        var name = parts[^1].ToLowerInvariant();
        return name.Length > 0 && parts.SkipLast(1).Contains(PrivilegedFolder, StringComparer.OrdinalIgnoreCase)
            ? $@"{PrivilegedFolder}\{name}"
            : name;
    }

    /// <summary>The line add-override writes.</summary>
    public static string Stamp(string key, DateTimeOffset at) =>
        $"{key}|{at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)}";

    public static OverrideEntry Parse(string text)
    {
        var bar = text.IndexOf('|');
        DateTimeOffset? since = bar >= 0 && DateTimeOffset.TryParse(text[(bar + 1)..], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        return new OverrideEntry(text.Trim(), KeyOf(text), since);
    }

    /// <summary>The newest entry that names this script, or null.</summary>
    public static OverrideEntry? For(IEnumerable<string> overrides, PayloadType type, string fileName)
    {
        var key = type == PayloadType.LoginPrivilegedOnce ? $@"{PrivilegedFolder}\{fileName}" : fileName;
        return overrides.Select(Parse)
            .Where(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Since)
            .FirstOrDefault();
    }
}

using System.Runtime.Versioning;
using StartSet.Core.Constants;

namespace StartSet.Infrastructure.Security;

/// <summary>
/// Which trigger files the service acts on, and from where.
/// </summary>
/// <remarks>
/// A trigger file is read for its name only; its content is never used. It lives in
/// either ScriptRoot, which only administrators can write, or TriggerDirectory, where any
/// user may create files. That is how a standard user asks for an on-demand run without
/// write access to anything StartSet executes.
///
/// The user-context triggers (.startset.ondemand, .startset.login) run payloads in the
/// signed-in user's own session, so they are honoured in either folder. The privileged
/// ones run payloads as SYSTEM and are honoured only in ScriptRoot: a file there was
/// written by an administrator, whichever account owns it. One in the triggers folder is
/// deleted and logged.
/// </remarks>
[SupportedOSPlatform("windows")]
public static class TriggerFiles
{
    /// <summary>Folders that are watched for trigger files.</summary>
    public static readonly string[] Directories = [Paths.ScriptRoot, Paths.TriggerDirectory];

    private static readonly HashSet<string> UserTriggers = new(StringComparer.OrdinalIgnoreCase)
    {
        Path.GetFileName(Paths.TriggerOnDemand),
        Path.GetFileName(Paths.TriggerLogin)
    };

    /// <summary>Every place the trigger named like <paramref name="triggerPath"/> may be.</summary>
    public static string[] LocationsOf(string triggerPath)
    {
        var name = Path.GetFileName(triggerPath);
        return Directories.Select(d => Path.Combine(d, name)).ToArray();
    }

    /// <summary>True when the trigger runs payloads as SYSTEM, or changes what the service does.</summary>
    public static bool IsPrivileged(string triggerPath) => !UserTriggers.Contains(Path.GetFileName(triggerPath));

    /// <summary>Whether the trigger at <paramref name="path"/> may be acted on, given where it is.</summary>
    public static TrustResult Evaluate(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        var inUserFolder = string.Equals(folder, Path.GetFullPath(Paths.TriggerDirectory), StringComparison.OrdinalIgnoreCase);
        if (!IsPrivileged(path) || !inUserFolder)
            return TrustResult.Trusted;
        return TrustResult.Untrusted(
            $"{Path.GetFileName(path)} runs payloads as SYSTEM and is honoured only in {Paths.ScriptRoot}, which only administrators can write; {Paths.TriggerDirectory} is open to every user");
    }
}

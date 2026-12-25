using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using StartSet.Infrastructure.Tracking;

namespace StartSet.Engine.Native;

/// <summary>
/// Who a session or process belongs to: SID, short name and, where this machine holds
/// it, UPN. Everything is read locally; nothing asks a domain controller or Entra ID.
/// </summary>
public static class SessionIdentity
{
    /// <summary>
    /// The user of desktop session <paramref name="sessionId"/>, or null when nobody is
    /// signed in to it and no other name is given.
    /// </summary>
    /// <param name="sessionId">The desktop session.</param>
    /// <param name="eventSid">The SID a logon event named, used when the session's token cannot be read.</param>
    /// <param name="knownAs">Other names the account has been reported under.</param>
    public static UserIdentity? OfSession(int sessionId, string? eventSid = null, params string?[] knownAs)
    {
        string? sid = null;
        string? upn = null;

        // Only SYSTEM may take another session's token; elsewhere this stays empty.
        if (sessionId > 0 && WTSQueryUserToken(sessionId, out var token))
        {
            using (token)
            {
                (sid, upn) = Read(token);
            }
        }

        sid ??= string.IsNullOrWhiteSpace(eventSid) ? null : eventSid.Trim();
        upn ??= sid is null ? null : CachedUpn(sid);

        var names = knownAs.Append(ShellReadiness.GetSessionUserName(sessionId)).Append(upn)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return sid is null && names.Count == 0 ? null : new UserIdentity(sid, names);
    }

    /// <summary>The user this process runs as.</summary>
    public static UserIdentity Current()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var (sid, upn) = Read(identity.AccessToken);
        return new UserIdentity(sid, upn is null ? [Environment.UserName] : [Environment.UserName, upn]);
    }

    /// <summary>
    /// The account a command line run tracks: this process's user when
    /// <paramref name="requested"/> is absent or names them, otherwise only the name given.
    /// </summary>
    public static UserIdentity ForCommandLine(string? requested)
    {
        var current = Current();
        if (string.IsNullOrWhiteSpace(requested))
            return current;

        var name = requested.Trim();
        var isCurrent = current.Names.Contains(name, StringComparer.OrdinalIgnoreCase) ||
            string.Equals(name, $"{Environment.UserDomainName}\\{Environment.UserName}", StringComparison.OrdinalIgnoreCase);
        return isCurrent ? current : new UserIdentity(null, [name]);
    }

    /// <summary>
    /// Every account <paramref name="requested"/> can mean, for clearing records: a short
    /// name, DOMAIN\name, UPN or SID. Empty when nothing on this machine matches.
    /// </summary>
    public static IReadOnlyList<UserIdentity> ForAccount(string requested)
    {
        var current = ForCommandLine(requested);
        if (current.Sid is not null)
            return [current];

        var accounts = LocalProfiles().ToList();
        try
        {
            var sid = new NTAccount(requested.Trim()).Translate(typeof(SecurityIdentifier)).Value;
            accounts.Add(new UserIdentity(sid, [requested.Trim()]));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            // Not a name Windows can look up; the profiles may still know it.
        }

        return Matching(requested, accounts)
            .Select(a => new UserIdentity(a.Sid, a.Names.Append(requested.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();
    }

    /// <summary>The accounts among <paramref name="accounts"/> that <paramref name="requested"/> can mean.</summary>
    internal static IReadOnlyList<UserIdentity> Matching(string requested, IEnumerable<UserIdentity> accounts)
    {
        var wanted = requested.Trim();
        var isSid = wanted.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase);
        var found = accounts.Where(a => isSid
                ? string.Equals(a.Sid, wanted, StringComparison.OrdinalIgnoreCase)
                : a.Names.Any(n => string.Equals(n, wanted, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(n[(n.LastIndexOf('\\') + 1)..], wanted, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(a => a.Sid, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return found.Count == 0 && isSid ? [new UserIdentity(wanted, [])] : found;
    }

    /// <summary>Accounts that have a profile here, under each name the machine holds for them.</summary>
    private static IEnumerable<UserIdentity> LocalProfiles()
    {
        using var profiles = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        foreach (var sid in profiles?.GetSubKeyNames() ?? [])
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !sid.StartsWith("S-1-12-1-", StringComparison.Ordinal))
                continue;

            var names = new List<string>();
            try
            {
                names.Add(new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value);
            }
            catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
            {
                // An account Windows cannot name right now.
            }

            if (CachedUpn(sid) is { } upn)
                names.Add(upn);

            using var profile = profiles!.OpenSubKey(sid);
            if (profile?.GetValue("ProfileImagePath") is string path && Path.GetFileName(path) is { Length: > 0 } folder)
                names.Add(folder);

            yield return new UserIdentity(sid, names);
        }
    }

    private static (string? Sid, string? Upn) Read(SafeAccessTokenHandle token)
    {
        try
        {
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            var sid = identity.User?.Value;

            var upn = sid is null ? null : CachedUpn(sid);
            if (upn is null && GetTokenInformation(token, TokenStatistics, out var statistics,
                    Marshal.SizeOf<Statistics>(), out _))
            {
                upn = LogonSessions.GetUpnOfLogon(statistics.AuthenticationId);
            }

            return (sid, string.IsNullOrWhiteSpace(upn) ? null : upn);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>The UPN Windows cached when an Entra ID or Microsoft account signed in.</summary>
    private static string? CachedUpn(string sid)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\IdentityStore\Cache\{sid}\IdentityCache\{sid}");
            return key?.GetValue("UserName") is string name && name.Contains('@') ? name : null;
        }
        catch
        {
            return null;
        }
    }

    private const int TokenStatistics = 10;

    [StructLayout(LayoutKind.Sequential)]
    private struct Statistics
    {
        public ulong TokenId;
        public ulong AuthenticationId;
        public long ExpirationTime;
        public int TokenType;
        public int ImpersonationLevel;
        public uint DynamicCharged;
        public uint DynamicAvailable;
        public uint GroupCount;
        public uint PrivilegeCount;
        public ulong ModifiedId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle token, int informationClass, out Statistics information, int length, out int returnLength);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(int sessionId, out SafeAccessTokenHandle token);
}

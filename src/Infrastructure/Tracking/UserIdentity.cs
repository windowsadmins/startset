namespace StartSet.Infrastructure.Tracking;

/// <summary>
/// One account, under every name StartSet may meet it by.
/// </summary>
/// <param name="Sid">The account's SID, when it could be read.</param>
/// <param name="Names">Short name, UPN and any other form the account was reported as.</param>
public sealed record UserIdentity(string? Sid, IReadOnlyList<string> Names);

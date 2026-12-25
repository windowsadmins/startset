using FluentAssertions;
using StartSet.Core.Enums;
using StartSet.Core.Models;
using StartSet.Engine;
using StartSet.Infrastructure.Tracking;
using StartSet.Service.Workers;
using StartSet.Tests.Helpers;

namespace StartSet.Tests.Integration;

/// <summary>
/// Run-once records and per-user rules across the names one account arrives under.
/// </summary>
public class RunOnceIdentityTests : IDisposable
{
    private const string Sid = "S-1-12-1-1111111111-2222222222-3333333333-4444444444";
    private const string Upn = "john.smith@contoso.com";
    private const string ShortName = "jsmith";

    private readonly TempDirectory _temp = new();
    private readonly string _share;

    public RunOnceIdentityTests()
    {
        _share = Path.Combine(_temp.Path, "share");
        Directory.CreateDirectory(_share);
    }

    public void Dispose() => _temp.Dispose();

    private ExecutionEngine Engine(params string[] ignored)
    {
        var machine = new InMemorySettingsStore();
        if (ignored.Length > 0)
            machine.With("IgnoredUsers", ignored);
        var preferences = TestSettings.Service(machine: machine);
        preferences.Load(Path.Combine(_temp.Path, "no-such-config.yaml"));
        return new ExecutionEngine(preferences, _temp.Path, TestSettings.TrustAll, _share);
    }

    private static UserIdentity Entra => new(Sid, [ShortName, Upn]);

    private string Script(string folder) => _temp.CreateFile(Path.Combine(folder, "Once.cmd"), "exit 0");

    private void Record(string file, string script, PayloadType type) =>
        new RunOnceTracker(Path.Combine(_share, file), isCustomPath: true)
            .MarkAsExecuted(script, StartSet.Infrastructure.Validation.ChecksumService.ComputeChecksum(script), type.ToString());

    // Session 0 has no desktop: a login-once payload that is not on record is Deferred.
    private Task<List<ExecutionResult>> LoginOnce(string username, UserIdentity? user = null) =>
        Engine().ExecuteAsync([PayloadType.LoginOnce], username: username, waitForNetwork: false, sessionId: 0, user: user);

    [Theory]
    [InlineData("runonce-jsmith.json", Upn)]
    [InlineData("runonce-john.smith@contoso.com.json", ShortName)]
    public async Task ARecordUnderEitherOldNameStillCounts(string oldFile, string arrivesAs)
    {
        Record(oldFile, Script("login-once"), PayloadType.LoginOnce);

        var result = Assert.Single(await LoginOnce(arrivesAs, Entra));

        result.Status.Should().Be(ExecutionStatus.Skipped);
    }

    [Theory]
    [InlineData(Upn)]
    [InlineData(ShortName)]
    public async Task ARecordUnderTheSidCountsWhicheverNameArrives(string arrivesAs)
    {
        Record($"runonce-{Sid}.json", Script("login-once"), PayloadType.LoginOnce);

        var result = Assert.Single(await LoginOnce(arrivesAs, Entra));

        result.Status.Should().Be(ExecutionStatus.Skipped);
    }

    [Fact]
    public async Task APrivilegedOnceScriptRunsAtAnOrdinarySignInAndOncePerUser()
    {
        Script("login-privileged-once");
        var other = new UserIdentity("S-1-5-21-1-2-3-1001", ["alex"]);

        async Task<ExecutionStatus> SignIn(UserIdentity user) => Assert.Single(
            await LogonEventWorker.RunLoginBatchAsync(Engine(), user.Names[0], 0, user.Names[0], user)).Status;

        (await SignIn(Entra)).Should().Be(ExecutionStatus.Success);
        (await SignIn(Entra)).Should().Be(ExecutionStatus.Skipped);
        (await SignIn(other)).Should().Be(ExecutionStatus.Success);
    }

    [Fact]
    public async Task APrivilegedOnceScriptAlreadyRecordedForTheMachineDoesNotRunAgain()
    {
        Record("runonce-system.json", Script("login-privileged-once"), PayloadType.LoginPrivilegedOnce);

        var result = Assert.Single(await Engine().ExecuteAsync(
            [PayloadType.LoginPrivilegedOnce], username: ShortName, waitForNetwork: false, user: Entra));

        result.Status.Should().Be(ExecutionStatus.Skipped);
    }

    [Fact]
    public async Task APrivilegedOnceRecordDoesNotMarkALoginOnceScriptOfTheSameName()
    {
        Script("login-privileged-once");
        Script("login-once");
        await Engine().ExecuteAsync([PayloadType.LoginPrivilegedOnce], username: ShortName, waitForNetwork: false, user: Entra);

        var result = Assert.Single(await LoginOnce(ShortName, Entra));

        result.Status.Should().Be(ExecutionStatus.Deferred);
    }

    [Fact]
    public async Task AnIgnoredUpnMatchesWhenOnlyTheShortNameArrived()
    {
        Script("login-once");

        var results = await Engine(Upn).ExecuteAsync(
            [PayloadType.LoginOnce], username: ShortName, waitForNetwork: false, sessionId: 0, user: Entra);

        results.Should().BeEmpty();
    }
}

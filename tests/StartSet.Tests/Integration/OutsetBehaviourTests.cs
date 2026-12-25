using FluentAssertions;
using StartSet.CLI.Commands;
using StartSet.Core.Enums;
using StartSet.Core.Models;
using StartSet.Engine;
using StartSet.Engine.Native;
using StartSet.Infrastructure.Tracking;
using StartSet.Service.Workers;
using StartSet.Tests.Helpers;

namespace StartSet.Tests.Integration;

/// <summary>
/// The payload kinds behave as they do in macadmins/outset on the Mac.
/// </summary>
public class OutsetBehaviourTests : IDisposable
{
    private const string Sid = "S-1-12-1-1111111111-2222222222-3333333333-4444444444";
    private const string Upn = "john.smith@contoso.com";
    private const string ShortName = "jsmith";

    private readonly TempDirectory _temp = new();
    private readonly string _share;

    public OutsetBehaviourTests()
    {
        _share = Path.Combine(_temp.Path, "share");
        Directory.CreateDirectory(_share);
    }

    public void Dispose() => _temp.Dispose();

    private static UserIdentity User => new(Sid, [ShortName, Upn]);

    private ExecutionEngine Engine(string[]? overrides = null, string[]? ignored = null)
    {
        var machine = new InMemorySettingsStore();
        if (overrides is not null)
            machine.With("Overrides", overrides);
        if (ignored is not null)
            machine.With("IgnoredUsers", ignored);
        var preferences = TestSettings.Service(machine: machine);
        preferences.Load(Path.Combine(_temp.Path, "no-such-config.yaml"));
        return new ExecutionEngine(preferences, _temp.Path, TestSettings.TrustAll, _share);
    }

    private string Script(string folder, string name = "Once.cmd", string content = "@exit /b 0") =>
        _temp.CreateFile(Path.Combine(folder, name), content);

    private async Task<ExecutionStatus> Run(PayloadType type, params string[] overrides) =>
        Assert.Single(await Engine(overrides).ExecuteAsync(
            [type], username: ShortName, waitForNetwork: false, sessionId: 0, user: User)).Status;

    private RunOnceTracker Tracker(PayloadType type) => RunOnceTracker.For(type, User, _share);

    // ──────────────── once ────────────────

    [Fact]
    public async Task AChangedPrivilegedOnceScriptDoesNotRunAgain()
    {
        Script("login-privileged-once");
        (await Run(PayloadType.LoginPrivilegedOnce)).Should().Be(ExecutionStatus.Success);

        Script("login-privileged-once", content: "@rem changed\r\n@exit /b 0");

        (await Run(PayloadType.LoginPrivilegedOnce)).Should().Be(ExecutionStatus.Skipped);
    }

    [Fact]
    public async Task AChangedLoginOnceScriptDoesNotRunAgain()
    {
        var script = Script("login-once");
        Tracker(PayloadType.LoginOnce).MarkAsExecuted(script, "sha256:as-it-was", nameof(PayloadType.LoginOnce));

        (await Run(PayloadType.LoginOnce)).Should().Be(ExecutionStatus.Skipped);
    }

    // ──────────────── overrides ────────────────

    [Theory]
    [InlineData("once.cmd", PayloadType.LoginOnce, ExecutionStatus.Deferred)]
    [InlineData("once.cmd", PayloadType.LoginPrivilegedOnce, ExecutionStatus.Skipped)]
    [InlineData(@"login-privileged-once\once.cmd", PayloadType.LoginPrivilegedOnce, ExecutionStatus.Success)]
    [InlineData(@"login-privileged-once\once.cmd", PayloadType.LoginOnce, ExecutionStatus.Skipped)]
    public async Task AnOverrideNamesLoginOnceUnlessItNamesTheOtherFolder(string entry, PayloadType type, ExecutionStatus expected)
    {
        var folder = type == PayloadType.LoginOnce ? "login-once" : "login-privileged-once";
        var script = Script(folder);
        Tracker(type).MarkAsExecuted(script, "", type.ToString());

        (await Run(type, entry)).Should().Be(expected);
    }

    [Fact]
    public async Task AnOverrideRunsAPrivilegedOnceScriptOnceMoreNotEveryTime()
    {
        Script("login-privileged-once");
        await Run(PayloadType.LoginPrivilegedOnce);
        const string entry = @"login-privileged-once\once.cmd";

        (await Run(PayloadType.LoginPrivilegedOnce, entry)).Should().Be(ExecutionStatus.Success);
        (await Run(PayloadType.LoginPrivilegedOnce, entry)).Should().Be(ExecutionStatus.Skipped);
    }

    [Fact]
    public async Task ADatedOverrideOlderThanTheRecordDoesNothing()
    {
        Script("login-privileged-once");
        await Run(PayloadType.LoginPrivilegedOnce);

        (await Run(PayloadType.LoginPrivilegedOnce, @"login-privileged-once\once.cmd|2020-01-01T00:00:00Z"))
            .Should().Be(ExecutionStatus.Skipped);
    }

    // ──────────────── boot-once ────────────────

    [Fact]
    public async Task AFailedBootOnceScriptIsDeletedLikeASuccessfulOne()
    {
        var script = Script("boot-once", content: "@exit /b 1");

        (await Run(PayloadType.BootOnce)).Should().Be(ExecutionStatus.Failed);

        File.Exists(script).Should().BeFalse();
    }

    [Fact]
    public async Task ABootOnceScriptDeliveredAgainRunsAgain()
    {
        Script("boot-once");
        await Run(PayloadType.BootOnce);
        Script("boot-once");

        (await Run(PayloadType.BootOnce)).Should().Be(ExecutionStatus.Success);
    }

    [Fact]
    public async Task ABootOnceScriptAnEarlierVersionRecordedDoesNotRunAgain()
    {
        var script = Script("boot-once");
        new RunOnceTracker(Path.Combine(_share, "runonce-system.json"), isCustomPath: true).MarkAsExecuted(
            script, StartSet.Infrastructure.Validation.ChecksumService.ComputeChecksum(script), nameof(PayloadType.BootOnce));

        (await Run(PayloadType.BootOnce)).Should().Be(ExecutionStatus.Skipped);
    }

    // ──────────────── on-demand ────────────────

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public async Task AnOnDemandPrivilegedScriptIsRemovedOnceItHasRun(string exitCode)
    {
        var script = Script("on-demand-privileged", content: $"@exit /b {exitCode}");

        await Run(PayloadType.OnDemandPrivileged);

        File.Exists(script).Should().BeFalse();
    }

    [Fact]
    public async Task AnOnDemandScriptThatCouldNotStartStays()
    {
        var script = Script("on-demand");

        (await Run(PayloadType.OnDemand)).Should().Be(ExecutionStatus.Deferred);

        File.Exists(script).Should().BeTrue();
    }

    [Fact]
    public async Task IgnoredUsersDoNotStopAnOnDemandRun()
    {
        Script("on-demand");

        var results = await Engine(ignored: [ShortName]).ExecuteAsync(
            [PayloadType.OnDemand], username: ShortName, waitForNetwork: false, sessionId: 0);

        results.Should().ContainSingle();
    }

    [Fact]
    public void APrivilegedOnDemandRunWaitsForASignIn()
    {
        TriggerWatcherWorker.ReadyToRun([PayloadType.OnDemandPrivileged], signedIn: false).Should().BeFalse();
        TriggerWatcherWorker.ReadyToRun([PayloadType.OnDemandPrivileged], signedIn: true).Should().BeTrue();
        TriggerWatcherWorker.ReadyToRun([PayloadType.LoginPrivilegedEvery], signedIn: false).Should().BeTrue();
    }

    [Theory]
    [InlineData(PayloadType.LoginOnce, ShortName)]
    [InlineData(PayloadType.LoginPrivilegedOnce, ShortName)]
    [InlineData(PayloadType.OnDemandPrivileged, null)]
    public void ATriggeredLoginRunHonoursIgnoredUsers(PayloadType type, string? expected)
    {
        TriggerWatcherWorker.IgnoredCheckName([type], User).Should().Be(expected);
    }

    // ──────────────── login-window ────────────────

    [Fact]
    public void LoginWindowScriptsRunOnlyWhileNobodyIsSignedIn()
    {
        BootWorker.LoginWindowAtStart(signedIn: false).Should().BeTrue();
        BootWorker.LoginWindowAtStart(signedIn: true).Should().BeFalse();
        LogonEventWorker.LoginWindowAfterSignOut(signedIn: false, shuttingDown: false).Should().BeTrue();
        LogonEventWorker.LoginWindowAfterSignOut(signedIn: true, shuttingDown: false).Should().BeFalse();
        LogonEventWorker.LoginWindowAfterSignOut(signedIn: false, shuttingDown: true).Should().BeFalse();
    }

    // ──────────────── clearing a record ────────────────

    [Theory]
    [InlineData("jsmith")]
    [InlineData("JSMITH")]
    [InlineData(Upn)]
    [InlineData(@"AzureAD\jsmith")]
    [InlineData(Sid)]
    public void AUserIsResolvedToTheAccountTheRecordsAreKeyedBy(string requested)
    {
        var accounts = new[]
        {
            new UserIdentity("S-1-5-21-1-2-3-1001", ["alex", @"PC\alex"]),
            new UserIdentity(Sid, [@"AzureAD\jsmith", Upn])
        };

        SessionIdentity.Matching(requested, accounts).Should().ContainSingle().Which.Sid.Should().Be(Sid);
    }

    [Theory]
    [InlineData(PayloadType.LoginOnce)]
    [InlineData(PayloadType.LoginPrivilegedOnce)]
    public void ClearingARecordClearsTheOneKeyedBySid(PayloadType type)
    {
        Tracker(type).MarkAsExecuted("once.cmd", "", type.ToString());

        OverrideCommand.ClearRunOnce("once.cmd", User, _share).Should().BeTrue();

        Tracker(type).HasExecuted("once.cmd").Should().BeFalse();
    }

    [Fact]
    public void ClearingOneUsersRecordLeavesAMachineRecordForEveryoneElse()
    {
        new RunOnceTracker(Path.Combine(_share, "runonce-system.json"), isCustomPath: true)
            .MarkAsExecuted("once.cmd", "", nameof(PayloadType.LoginPrivilegedOnce));

        OverrideCommand.ClearRunOnce("once.cmd", User, _share).Should().BeTrue();

        Tracker(PayloadType.LoginPrivilegedOnce).HasExecuted("once.cmd").Should().BeFalse();
        RunOnceTracker.For(PayloadType.LoginPrivilegedOnce, new UserIdentity("S-1-5-21-9", ["alex"]), _share)
            .HasExecuted("once.cmd").Should().BeTrue();
    }
}

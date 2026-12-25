using System.Diagnostics;
using System.Security.Principal;
using FluentAssertions;
using StartSet.Engine.Native;
using StartSet.Tests.Helpers;

namespace StartSet.Tests.Engine;

public class UserSessionTimeoutTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // Launches with the test's own token: taking another session's token needs SYSTEM.
    [Fact]
    public void TimedOutPayload_DoesNotLeaveItsChildRunning()
    {
        var pidFile = Path.Combine(_temp.Path, "child.pid");
        var scriptPath = _temp.CreateFile("hang.ps1",
            "$child = Start-Process ping.exe -ArgumentList '-n','120','127.0.0.1' -PassThru -WindowStyle Hidden\n" +
            $"Set-Content -Path '{pidFile}' -Value $child.Id\n" +
            "Start-Sleep -Seconds 120");
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

        using var identity = WindowsIdentity.GetCurrent();
        var result = UserSessionLauncher.Launch(
            identity.AccessToken, IntPtr.Zero, powershell,
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            _temp.Path, TimeSpan.FromSeconds(20));

        result.Launched.Should().BeTrue(result.FailureReason);
        result.TimedOut.Should().BeTrue(result.StandardError);
        File.Exists(pidFile).Should().BeTrue("the payload must have started its child");

        var childId = int.Parse(File.ReadAllText(pidFile).Trim());
        Process? child = null;
        try { child = Process.GetProcessById(childId); }
        catch (ArgumentException) { }

        var exited = child is null || child.WaitForExit(5000);
        if (!exited) child!.Kill();
        exited.Should().BeTrue("a timed-out payload takes its process tree with it");
    }
}

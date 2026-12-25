using FluentAssertions;
using StartSet.CLI;
using StartSet.Infrastructure.Configuration;

namespace StartSet.Tests.CLI;

public class ExitCodeTests : IDisposable
{
    public void Dispose() => Environment.ExitCode = 0;

    private static Task<int> Run(params string[] args) =>
        Program.InvokeAsync(Program.BuildRootCommand(new PreferencesService()), args);

    [Theory]
    [InlineData("process", "no-such-type")]
    [InlineData("add", "no-such-script.ps1", "--type", "boot-once")]
    [InlineData("remove", "script.ps1", "--type", "no-such-type")]
    [InlineData("checksum", "no-such-file.ps1")]
    public async Task FailedCommand_ExitsNonZero(params string[] args)
    {
        Environment.ExitCode = 0;

        (await Run(args)).Should().Be(1);
    }

    [Fact]
    public async Task SuccessfulCommand_ExitsZero()
    {
        Environment.ExitCode = 0;

        (await Run("list-ignored-users")).Should().Be(0);
    }
}

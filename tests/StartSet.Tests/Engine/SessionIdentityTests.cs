using System.Security.Principal;
using FluentAssertions;
using StartSet.Engine.Native;

namespace StartSet.Tests.Engine;

public class SessionIdentityTests
{
    [Fact]
    public void TheCurrentUserIsReadWithSidAndName()
    {
        using var current = WindowsIdentity.GetCurrent();

        var user = SessionIdentity.Current();

        user.Sid.Should().Be(current.User!.Value);
        user.Names.Should().Contain(Environment.UserName);
    }

    [Fact]
    public void ACommandLineNameForAnotherAccountCarriesNoSid()
    {
        SessionIdentity.ForCommandLine(Environment.UserName).Sid.Should().NotBeNull();
        SessionIdentity.ForCommandLine("someone-else").Should().BeEquivalentTo(
            new { Sid = (string?)null, Names = new[] { "someone-else" } });
    }
}

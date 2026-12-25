using FluentAssertions;
using StartSet.Core.Constants;
using StartSet.Service.Workers;

namespace StartSet.Tests.Service;

public class TriggerRoutingTests
{
    [Theory]
    [InlineData(Paths.TriggerOnDemand)]
    [InlineData(Paths.TriggerOnDemandPrivileged)]
    [InlineData(Paths.TriggerLogin)]
    [InlineData(Paths.TriggerLoginPrivileged)]
    [InlineData(Paths.TriggerCleanup)]
    public void EveryTrigger_IsRecognisedWhileTheServiceRuns(string trigger)
    {
        TriggerWatcherWorker.GetPayloadTypesForTrigger(trigger).Should().NotBeNull();
    }

    [Fact]
    public void OtherFiles_AreNotTriggers()
    {
        TriggerWatcherWorker.GetPayloadTypesForTrigger(@"C:\x\.startset.unknown").Should().BeNull();
    }
}

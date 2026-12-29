using FesticalDoomsday.Client.Backend;

namespace FesticalDoomsday.Client.Tests;

public class FarmWatchdogPolicyTests
{
    [Fact]
    public void LowMarchCount_RefreshesAfterTwoMinutesThenReconnectsAfterOneMoreMinute()
    {
        var policy = new FarmWatchdogPolicy();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(FarmWatchdogAction.None, policy.Evaluate(start, eligible: true, activeMarches: 2));
        Assert.Equal(FarmWatchdogAction.RefreshState,
            policy.Evaluate(start.Add(FarmWatchdogPolicy.LowMarchesThreshold), eligible: true, activeMarches: 2));
        policy.MarkRefreshCompleted(start.AddMinutes(2));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(2).AddSeconds(59), eligible: true, activeMarches: 2));
        Assert.Equal(FarmWatchdogAction.Reconnect,
            policy.Evaluate(start.AddMinutes(3), eligible: true, activeMarches: 2));
        policy.MarkReconnectStarted(start.AddMinutes(3));
    }

    [Fact]
    public void ThreeRepeatedMarchQueueErrors_TriggerRefreshAndCooldownPreventsReconnectLoop()
    {
        var policy = new FarmWatchdogPolicy();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        policy.RecordQueueError(start);
        policy.RecordQueueError(start.AddSeconds(10));
        policy.RecordQueueError(start.AddSeconds(20));

        Assert.Equal(FarmWatchdogAction.RefreshState,
            policy.Evaluate(start.AddSeconds(20), eligible: true, activeMarches: 0));
        policy.MarkRefreshCompleted(start.AddSeconds(20));
        Assert.Equal(FarmWatchdogAction.Reconnect,
            policy.Evaluate(start.AddSeconds(80), eligible: true, activeMarches: 0));
        policy.MarkReconnectStarted(start.AddSeconds(80));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(4), eligible: true, activeMarches: 0));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.Add(FarmWatchdogPolicy.ReconnectCooldown), eligible: false, activeMarches: 0));
    }

    [Fact]
    public void RecoveringThreeMarchesOrBecomingIneligibleCancelsPendingRecovery()
    {
        var policy = new FarmWatchdogPolicy();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(FarmWatchdogAction.None, policy.Evaluate(start, eligible: true, activeMarches: 1));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(1), eligible: true, activeMarches: 3));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(3), eligible: false, activeMarches: 1));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(4), eligible: true, activeMarches: 1));
    }
}

using FesticalDoomsday.Client.Backend;

namespace FesticalDoomsday.Client.Tests;

public class FarmWatchdogPolicyTests
{
    [Fact]
    public void LowMarchCount_RefreshesAfterThreeMinutesThenReconnectsAfterTwoMore()
    {
        var policy = new FarmWatchdogPolicy();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(FarmWatchdogAction.None, policy.Evaluate(start, eligible: true, activeMarches: 2));
        Assert.Equal(FarmWatchdogAction.RefreshState,
            policy.Evaluate(start.Add(FarmWatchdogPolicy.LowMarchesThreshold), eligible: true, activeMarches: 2));
        policy.MarkRefreshCompleted(start.AddMinutes(3));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(4).AddSeconds(59), eligible: true, activeMarches: 2));
        Assert.Equal(FarmWatchdogAction.Reconnect,
            policy.Evaluate(start.AddMinutes(5), eligible: true, activeMarches: 2));
        policy.MarkReconnectStarted(start.AddMinutes(5));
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
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(4), eligible: true, activeMarches: 0));
        var stuck = start.AddSeconds(20).Add(FarmWatchdogPolicy.StuckBeforeReconnect);
        Assert.Equal(FarmWatchdogAction.Reconnect,
            policy.Evaluate(stuck, eligible: true, activeMarches: 0));
        policy.MarkReconnectStarted(stuck);
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(stuck.AddMinutes(15), eligible: true, activeMarches: 0));
        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.Add(FarmWatchdogPolicy.ReconnectCooldown), eligible: false, activeMarches: 0));
    }

    [Fact]
    public void RefusedDispatch_HoldsRefreshAndReconnect()
    {
        var policy = new FarmWatchdogPolicy();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        policy.Evaluate(start, eligible: true, activeMarches: 2);
        policy.RecordRefusedDispatch(start.AddMinutes(2));

        Assert.Equal(FarmWatchdogAction.None,
            policy.Evaluate(start.AddMinutes(10), eligible: true, activeMarches: 0));
        var released = start.AddMinutes(2).Add(FarmWatchdogPolicy.RefusedDispatchHold);
        Assert.Equal(FarmWatchdogAction.None, policy.Evaluate(released, eligible: true, activeMarches: 2));
        Assert.Equal(FarmWatchdogAction.RefreshState,
            policy.Evaluate(released.Add(FarmWatchdogPolicy.LowMarchesThreshold), eligible: true, activeMarches: 2));
    }

    [Fact]
    public void EmptyMarchSlot_StallsEvenWhileRefusalsHoldTheWatchdog()
    {
        var policy = new FarmWatchdogPolicy();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        policy.RecordRefusedDispatch(start);
        Assert.False(policy.IsStalled(start, eligible: true, hasFreeMarch: true));
        policy.RecordAcceptedMarch();
        Assert.False(policy.IsStalled(start.AddMinutes(1), eligible: true, hasFreeMarch: true));
        Assert.False(policy.IsStalled(start.AddMinutes(10), eligible: true, hasFreeMarch: true));
        Assert.True(policy.IsStalled(start.AddMinutes(11), eligible: true, hasFreeMarch: true));
    }

    [Fact]
    public void RestartsThatFillNothing_BackOff()
    {
        var policy = new FarmWatchdogPolicy();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        policy.MarkRestartQueued(start);
        policy.MarkRestartQueued(start);
        var normal = start.Add(FarmWatchdogPolicy.ReconnectCooldown);
        policy.IsStalled(normal.AddMinutes(-10), eligible: true, hasFreeMarch: true);
        Assert.False(policy.IsStalled(normal, eligible: true, hasFreeMarch: true));
        Assert.True(policy.IsStalled(start.Add(FarmWatchdogPolicy.FruitlessRestartCooldown),
            eligible: true, hasFreeMarch: true));
    }

    [Fact]
    public void RestartPacer_LetsOneAccountPerMinuteRestart()
    {
        var pacer = new FarmRestartPacer();
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(pacer.TryTake(start));
        Assert.False(pacer.TryTake(start.AddSeconds(59)));
        Assert.True(pacer.TryTake(start.Add(FarmRestartPacer.Spacing)));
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

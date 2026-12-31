using FesticalDoomsday.Client.Services;

namespace FesticalDoomsday.Client.Tests;

public class GrowUpRotationPlannerTests
{
    [Fact]
    public void NextBatch_TakesFirstBatchAndAdvancesCursor()
    {
        var queue = new[] { "a", "b", "c", "d", "e" };

        var batch = GrowUpRotationPlanner.NextBatch(queue, 0, 3, out var nextCursor);

        Assert.Equal(new[] { "a", "b", "c" }, batch);
        Assert.Equal(3, nextCursor);
    }

    [Fact]
    public void NextBatch_WrapsAroundQueueEnd()
    {
        var queue = new[] { "a", "b", "c", "d", "e" };

        var batch = GrowUpRotationPlanner.NextBatch(queue, 3, 3, out var nextCursor);

        Assert.Equal(new[] { "d", "e", "a" }, batch);
        Assert.Equal(1, nextCursor);
    }

    [Fact]
    public void NextBatch_ClampsBatchToQueueSize()
    {
        var queue = new[] { "a", "b" };

        var batch = GrowUpRotationPlanner.NextBatch(queue, 0, 3, out var nextCursor);

        Assert.Equal(new[] { "a", "b" }, batch);
        Assert.Equal(0, nextCursor);
    }

    [Fact]
    public void NextBatch_CursorBeyondShrunkQueueIsNormalized()
    {
        var queue = new[] { "a", "b", "c" };

        var batch = GrowUpRotationPlanner.NextBatch(queue, 7, 2, out var nextCursor);

        Assert.Equal(new[] { "b", "c" }, batch);
        Assert.Equal(0, nextCursor);
    }

    [Fact]
    public void NextBatch_EmptyQueueReturnsEmptyBatch()
    {
        var batch = GrowUpRotationPlanner.NextBatch(Array.Empty<string>(), 4, 3, out var nextCursor);

        Assert.Empty(batch);
        Assert.Equal(0, nextCursor);
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData(" 5 ", 5)]
    [InlineData("0", 3)]
    [InlineData("-2", 3)]
    [InlineData("abc", 3)]
    [InlineData("", 3)]
    [InlineData(null, 3)]
    public void ParseSetting_FallsBackForInvalidInput(string? text, int expected)
    {
        Assert.Equal(expected, GrowUpRotationPlanner.ParseSetting(text, 3, 100));
    }

    [Fact]
    public void ParseSetting_ClampsToMaximum()
    {
        Assert.Equal(100, GrowUpRotationPlanner.ParseSetting("5000", 3, 100));
    }

    [Fact]
    public void Defaults_OneAccountForFourMinutes()
    {
        Assert.Equal(1, GrowUpRotationPlanner.DefaultBatchSize);
        Assert.Equal(4, GrowUpRotationPlanner.DefaultBatchMinutes);
    }

    [Fact]
    public void PlanStep_WakesNextBatchAndSleepsPreviousOne()
    {
        var queue = new[] { "a", "b", "c" };

        var plan = GrowUpRotationPlanner.PlanStep(queue, 1, 1, 1, new[] { "a" });

        Assert.Equal(new[] { "b" }, plan.Batch);
        Assert.Equal(new[] { "b" }, plan.ToWake);
        Assert.Equal(new[] { "a" }, plan.ToSleep);
        Assert.Equal(2, plan.NextCursor);
        Assert.Equal(2, plan.BatchNumber);
        Assert.Equal(3, plan.BatchCount);
    }

    [Fact]
    public void PlanStep_DoesNotRewakeAccountsThatAreAlreadyActive()
    {
        var queue = new[] { "a", "b", "c" };

        var plan = GrowUpRotationPlanner.PlanStep(queue, 0, 2, 0, new[] { "a" });

        Assert.Equal(new[] { "a", "b" }, plan.Batch);
        Assert.Equal(new[] { "b" }, plan.ToWake);
        Assert.Empty(plan.ToSleep);
        Assert.Equal(1, plan.BatchNumber);
        Assert.Equal(2, plan.BatchCount);
    }

    [Fact]
    public void PlanStep_EmptyQueueSleepsEveryActiveAccount()
    {
        var plan = GrowUpRotationPlanner.PlanStep(Array.Empty<string>(), 0, 1, 0, new[] { "a" });

        Assert.Empty(plan.Batch);
        Assert.Empty(plan.ToWake);
        Assert.Equal(new[] { "a" }, plan.ToSleep);
        Assert.Equal(0, plan.BatchNumber);
        Assert.Equal(0, plan.BatchCount);
    }

    [Theory]
    [InlineData(5, 1, 5)]
    [InlineData(5, 2, 3)]
    [InlineData(4, 4, 1)]
    [InlineData(0, 1, 0)]
    [InlineData(3, 0, 0)]
    public void CountBatches_RoundsUpPartialBatches(int queueCount, int batchSize, int expected)
    {
        Assert.Equal(expected, GrowUpRotationPlanner.CountBatches(queueCount, batchSize));
    }
}

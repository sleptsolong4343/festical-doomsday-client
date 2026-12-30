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
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FesticalDoomsday.Client.Services;

public static class GrowUpRotationPlanner
{
    public const int DefaultBatchSize = 1;
    public const int DefaultBatchMinutes = 4;

    /// <summary>One rotation step: which accounts to wake, which to put back to sleep, and the batch shown in the status.</summary>
    public readonly record struct Step<T>(
        IReadOnlyList<T> Batch,
        IReadOnlyList<T> ToWake,
        IReadOnlyList<T> ToSleep,
        int NextCursor,
        int BatchNumber,
        int BatchCount);

    public static int CountBatches(int queueCount, int batchSize)
    {
        return queueCount <= 0 || batchSize <= 0 ? 0 : (queueCount + batchSize - 1) / batchSize;
    }

    /// <summary>
    /// Plans one rotation step. <paramref name="active"/> are the accounts that currently run GrowUP and training;
    /// accounts outside the new batch go to sleep, accounts inside it are woken.
    /// </summary>
    public static Step<T> PlanStep<T>(
        IReadOnlyList<T> queue,
        int cursor,
        int batchSize,
        int stepIndex,
        IEnumerable<T> active,
        IEqualityComparer<T>? comparer = null)
    {
        comparer ??= EqualityComparer<T>.Default;
        var batch = NextBatch(queue, cursor, batchSize, out var nextCursor);
        var batchSet = new HashSet<T>(batch, comparer);
        var activeList = active.ToList();
        var activeSet = new HashSet<T>(activeList, comparer);

        var toSleep = activeList.Where(item => !batchSet.Contains(item)).ToList();
        var toWake = batch.Where(item => !activeSet.Contains(item)).ToList();
        var batchCount = CountBatches(queue.Count, batchSize);
        var batchNumber = batch.Count == 0 ? 0 : stepIndex % batchCount + 1;
        return new Step<T>(batch, toWake, toSleep, nextCursor, batchNumber, batchCount);
    }

    public static IReadOnlyList<T> NextBatch<T>(IReadOnlyList<T> queue, int cursor, int batchSize, out int nextCursor)
    {
        if (queue.Count == 0 || batchSize <= 0)
        {
            nextCursor = 0;
            return Array.Empty<T>();
        }

        var count = Math.Min(batchSize, queue.Count);
        var start = ((cursor % queue.Count) + queue.Count) % queue.Count;
        var batch = new List<T>(count);
        for (var i = 0; i < count; i++)
        {
            batch.Add(queue[(start + i) % queue.Count]);
        }

        nextCursor = (start + count) % queue.Count;
        return batch;
    }

    public static int ParseSetting(string? text, int fallback, int max)
    {
        if (!int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            return fallback;
        }

        return Math.Min(value, max);
    }
}

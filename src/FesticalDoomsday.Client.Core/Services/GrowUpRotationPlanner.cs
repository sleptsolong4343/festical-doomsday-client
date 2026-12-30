using System;
using System.Collections.Generic;
using System.Globalization;

namespace FesticalDoomsday.Client.Services;

public static class GrowUpRotationPlanner
{
    public const int DefaultBatchSize = 3;
    public const int DefaultBatchMinutes = 7;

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

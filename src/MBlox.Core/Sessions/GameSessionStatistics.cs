namespace MBlox.Core.Sessions;

public sealed record GameSessionDay(DateOnly Day, TimeSpan Duration);
public sealed record GameSessionTotal(long PlaceId, string Name, TimeSpan Duration, int Sessions);
public sealed record GameSessionSummary(TimeSpan Today, TimeSpan Total,
    IReadOnlyList<GameSessionDay> Days, IReadOnlyList<GameSession> Recent, IReadOnlyList<GameSessionTotal> Games);

public static class GameSessionStatistics
{
    /// <summary>Local calendar buckets, with actual elapsed UTC time; totals cover all retained history.</summary>
    public static GameSessionSummary Calculate(IEnumerable<GameSession> sessions, DateTimeOffset now,
        TimeZoneInfo zone, int days = 7, int recentCount = 10)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(zone);
        if (days is < 1 or > 366) throw new ArgumentOutOfRangeException(nameof(days));
        if (recentCount is < 0 or > GameSessionStore.RetainedSessions)
            throw new ArgumentOutOfRangeException(nameof(recentCount));

        var rows = GameSession.Normalize(sessions).Take(GameSessionStore.RetainedSessions).ToArray();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var first = today.AddDays(1 - days);
        var ticks = new long[days];

        if (rows.Length > 0)
        {
            // Partition in UTC rather than adding 24 hours to local midnight. Offset
            // transitions can shorten, lengthen or even skip a local day.
            var spans = LocalSpans(first, days, zone);
            foreach (var row in rows)
                foreach (var span in spans)
                {
                    var start = row.StartedUtc > span.Start ? row.StartedUtc : span.Start;
                    var end = row.EndedUtc < span.End ? row.EndedUtc : span.End;
                    if (end > start) ticks[span.Day] += (end - start).Ticks;
                }
        }

        var buckets = Enumerable.Range(0, days)
            .Select(i => new GameSessionDay(first.AddDays(i), TimeSpan.FromTicks(ticks[i]))).ToArray();
        var games = rows.GroupBy(row => row.PlaceId)
            .Select(group => new GameSessionTotal(group.Key, group.First().Name,
                TimeSpan.FromTicks(group.Sum(row => row.Duration.Ticks)), group.Count()))
            .OrderByDescending(game => game.Duration)
            .ThenBy(game => game.PlaceId).ToArray();
        return new(buckets[^1].Duration,
            TimeSpan.FromTicks(rows.Sum(row => row.Duration.Ticks)), buckets, rows.Take(recentCount).ToArray(), games);
    }

    private sealed record UtcSpan(int Day, DateTimeOffset Start, DateTimeOffset End);

    private static List<UtcSpan> LocalSpans(DateOnly first, int days, TimeZoneInfo zone)
    {
        // UTC offsets are at most 14 hours in magnitude. A day on either side
        // covers every possible UTC instant of the requested local dates.
        var start = new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).AddDays(-1);
        var limit = new DateTimeOffset(first.AddDays(days).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).AddDays(1);
        var spans = new List<UtcSpan>(days + 2);
        var cursor = start;

        while (cursor < limit)
        {
            var offset = zone.GetUtcOffset(cursor);
            var probe = cursor.AddHours(1);
            if (probe > limit) probe = limit;
            // ponytail: actual civil time zones do not change offset twice within an
            // hour. Locate any transition to the tick instead of rounding its duration.
            var boundary = zone.GetUtcOffset(probe) == offset ? probe : OffsetBoundary(cursor, probe, offset, zone);
            var local = cursor.ToOffset(offset).DateTime;
            var nextMidnight = new DateTimeOffset(local.Date.AddDays(1), offset).ToUniversalTime();
            if (nextMidnight < boundary) boundary = nextMidnight;

            var day = DateOnly.FromDateTime(local).DayNumber - first.DayNumber;
            if (day >= 0 && day < days)
            {
                if (spans.Count > 0 && spans[^1].Day == day && spans[^1].End == cursor)
                    spans[^1] = spans[^1] with { End = boundary };
                else
                    spans.Add(new(day, cursor, boundary));
            }
            cursor = boundary;
        }
        return spans;
    }

    private static DateTimeOffset OffsetBoundary(DateTimeOffset start, DateTimeOffset end,
        TimeSpan offset, TimeZoneInfo zone)
    {
        long left = start.UtcTicks, right = end.UtcTicks;
        while (right - left > 1)
        {
            long mid = left + (right - left) / 2;
            if (zone.GetUtcOffset(new DateTimeOffset(mid, TimeSpan.Zero)) == offset) left = mid;
            else right = mid;
        }
        return new DateTimeOffset(right, TimeSpan.Zero);
    }
}

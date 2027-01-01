using System.Globalization;

namespace MWPFProject_Timer;

internal static class CompactBusinessDay
{
    internal static string Current() => Format(Of(DateTimeOffset.UtcNow, TimeZoneInfo.Local));

    internal static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static (DateTimeOffset From, DateTimeOffset Until) Range(string day, TimeZoneInfo zone)
    {
        var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return (Boundary(date, zone), Boundary(date.AddDays(1), zone));
    }

    internal static long SecondsOnDay(CompactRecordedEntry entry, string day, TimeZoneInfo zone)
    {
        if (entry.WorkDate is { } explicitDay)
            return explicitDay == day ? entry.DurationSeconds : 0;
        if (entry.StartedAt is not { } start || entry.EndedAt is not { } end || end < start) return 0;
        if (end == start) return Format(Of(start, zone)) == day ? entry.DurationSeconds : 0;

        var (from, until) = Range(day, zone);
        if (end <= from || start >= until) return 0;
        long AllocatedThrough(DateTimeOffset instant) => instant >= end ? entry.DurationSeconds
            : instant <= start ? 0
            : (long)((decimal)entry.DurationSeconds * (instant - start).Ticks / (end - start).Ticks);
        return AllocatedThrough(until) - AllocatedThrough(from);
    }

    internal static IEnumerable<string> EnumerateBusinessDays(CompactRecordedEntry entry, TimeZoneInfo zone)
    {
        if (entry.WorkDate is { } workDate)
        {
            yield return workDate;
            yield break;
        }

        if (entry.StartedAt is not { } start || entry.EndedAt is not { } end || end < start)
            yield break;

        DateOnly first = Of(start, zone);
        DateOnly last = Of(end, zone);
        for (DateOnly day = first; day <= last; day = day.AddDays(1))
            yield return Format(day);
    }

    private static DateOnly Of(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
        return instant < Boundary(date, zone) ? date.AddDays(-1) : date;
    }

    private static DateTimeOffset Boundary(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(new TimeOnly(4, 0));
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    internal static IEnumerable<CompactEntry> CreateEntries(ActiveSession session, string deviceId)
    {
        if (session.Seconds <= 0) yield break;
        if (session.GoalId is null && !session.IsCheckpoint)
        {
            yield return new(session.Id, session.TaskId, session.Title, deviceId,
                session.StartedAt, session.Checkpoint, session.Seconds,
                AlgorithmProblemNumber: session.AlgorithmProblemNumber);
            yield break;
        }

        var zone = session.TimeZoneId is { } id ? TimeZoneInfo.FindSystemTimeZoneById(id) : TimeZoneInfo.Local;
        var startDay = Of(session.StartedAt, zone);
        long allocated = 0;
        int segment = 0;
        for (var cursor = session.StartedAt; cursor < session.Checkpoint;)
        {
            var date = Of(cursor, zone);
            var end = Boundary(date.AddDays(1), zone);
            if (end > session.Checkpoint) end = session.Checkpoint;
            long cumulative = end == session.Checkpoint
                ? session.Seconds
                : (end - session.StartedAt).Ticks / TimeSpan.TicksPerSecond;
            if (cumulative > allocated)
                yield return new(session.IsCheckpoint ? $"{session.Id}-{Format(date)}" : $"{session.Id}-{segment}",
                    session.GoalId is null || date == startDay ? session.TaskId : null,
                    session.Title, deviceId, cursor, end, cumulative - allocated, session.GoalId, Format(date),
                    session.IsCheckpoint, session.AlgorithmProblemNumber);

            allocated = cumulative;
            cursor = end;
            segment++;
        }
    }
}

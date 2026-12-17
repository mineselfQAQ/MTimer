using System.Globalization;

namespace MWPFProject_Timer;

internal static class CompactBusinessDay
{
    internal static string Current() => Format(Of(DateTimeOffset.UtcNow, TimeZoneInfo.Local));

    internal static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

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
        if (session.GoalId is not { } goalId)
        {
            yield return new(session.Id, session.TaskId, session.Title, deviceId,
                session.StartedAt, session.Checkpoint, session.Seconds);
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
                yield return new($"{session.Id}-{segment}", date == startDay ? session.TaskId : null,
                    session.Title, deviceId, cursor, end, cumulative - allocated, goalId, Format(date));

            allocated = cumulative;
            cursor = end;
            segment++;
        }
    }
}

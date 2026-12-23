using HomeGroup.API.Data;
using HomeGroup.API.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace HomeGroup.API.Services;

public record ScheduledMeeting(DateOnly Date, TimeOnly? Start, TimeOnly? End);

/// <summary>
/// Single source of truth for "when does this group meet": the group's weekly day plus
/// CalendarEvent overrides (IsHomeGroupMeeting true = real meeting, false = cancelled or moved away).
/// </summary>
public class MeetingScheduleService(AppDbContext db)
{
    private static readonly TimeZoneInfo KyivTz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv");

    // English names were once saved by the Telegram bot, so they are accepted too.
    private static readonly Dictionary<string, DayOfWeek> Days = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Понеділок"] = DayOfWeek.Monday, ["Monday"] = DayOfWeek.Monday,
        ["Вівторок"] = DayOfWeek.Tuesday, ["Tuesday"] = DayOfWeek.Tuesday,
        ["Середа"] = DayOfWeek.Wednesday, ["Wednesday"] = DayOfWeek.Wednesday,
        ["Четвер"] = DayOfWeek.Thursday, ["Thursday"] = DayOfWeek.Thursday,
        ["Пʼятниця"] = DayOfWeek.Friday, ["П'ятниця"] = DayOfWeek.Friday, ["Friday"] = DayOfWeek.Friday,
        ["Субота"] = DayOfWeek.Saturday, ["Saturday"] = DayOfWeek.Saturday,
        ["Неділя"] = DayOfWeek.Sunday, ["Sunday"] = DayOfWeek.Sunday,
    };

    public static bool TryParseDay(string? day, out DayOfWeek result) => Days.TryGetValue(day ?? "", out result);

    public static DateTime ToKyiv(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), KyivTz);

    public static DateTimeOffset ToKyiv(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, KyivTz);

    public static DateTime KyivNow() => ToKyiv(DateTime.UtcNow);

    public static DateOnly KyivToday() => DateOnly.FromDateTime(KyivNow());

    public static DateOnly WeekMonday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    public static TimeOnly? ParseTime(string? time) => TimeOnly.TryParse(time, out var t) ? t : null;

    /// <summary>Overrides for the given groups, wide enough for FindNext and FindPrevious.</summary>
    public async Task<ILookup<long, CalendarEvent>> LoadOverridesAsync(IReadOnlyCollection<long> groupIds)
    {
        var from = KyivToday().AddDays(-SearchWeeks * 7 - 7);
        var events = await db.CalendarEvents
            .Where(e => e.Type == CalendarEventType.HomeGroup && !e.IsRecurring
                && e.HomeGroupId != null && groupIds.Contains(e.HomeGroupId.Value)
                && e.Date >= from && e.IsHomeGroupMeeting != null)
            .ToListAsync();
        return events.ToLookup(e => e.HomeGroupId!.Value);
    }

    public async Task<List<CalendarEvent>> LoadOverridesAsync(long groupId) =>
        (await LoadOverridesAsync([groupId]))[groupId].ToList();

    private const int SearchWeeks = 26;

    public static ScheduledMeeting? FindNext(HomeGroupEntity group, IReadOnlyCollection<CalendarEvent> overrides, DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        return Build(group, overrides, today, today.AddDays(SearchWeeks * 7))
            .FirstOrDefault(m => !HasStarted(m, now));
    }

    public static ScheduledMeeting? FindPrevious(HomeGroupEntity group, IReadOnlyCollection<CalendarEvent> overrides, DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        return Build(group, overrides, today.AddDays(-SearchWeeks * 7), today)
            .LastOrDefault(m => HasStarted(m, now));
    }

    // A meeting today with no known time still counts as upcoming.
    private static bool HasStarted(ScheduledMeeting m, DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        return m.Date < today || (m.Date == today && m.Start.HasValue && TimeOnly.FromDateTime(now) >= m.Start);
    }

    /// <summary>All meetings between two dates (inclusive), in order.</summary>
    public static List<ScheduledMeeting> Build(
        HomeGroupEntity group, IReadOnlyCollection<CalendarEvent> overrides, DateOnly from, DateOnly to)
    {
        var start = ParseTime(group.MeetingTime);
        var end = ParseTime(group.MeetingEndTime);
        var hasDay = TryParseDay(group.MeetingDay, out var day);
        var byWeek = overrides
            .Where(e => e.Date.HasValue && e.IsHomeGroupMeeting.HasValue)
            .ToLookup(e => WeekMonday(e.Date!.Value));

        var result = new List<ScheduledMeeting>();
        for (var monday = WeekMonday(from); monday <= to; monday = monday.AddDays(7))
        {
            var week = byWeek[monday].ToList();
            var real = week.Where(e => e.IsHomeGroupMeeting == true).ToList();
            result.AddRange(real.Select(e => new ScheduledMeeting(e.Date!.Value, e.StartTime ?? start, e.EndTime ?? end)));

            if (!hasDay) continue;
            var defaultDate = monday.AddDays(((int)day + 6) % 7);

            // Any override replaces the week's usual meeting. The exception: a meeting pulled in from
            // another week after this week's usual one had already taken place.
            var defaultStands = week.Count == 0
                || (real.Count == week.Count && real.All(e =>
                    e.MovedFromDate.HasValue && WeekMonday(e.MovedFromDate.Value) != monday
                    && e.Date != defaultDate
                    && ToKyiv(e.CreatedAt) >= defaultDate.ToDateTime(start ?? TimeOnly.MinValue)));
            if (defaultStands) result.Add(new ScheduledMeeting(defaultDate, start, end));
        }

        return result.Where(m => m.Date >= from && m.Date <= to).DistinctBy(m => m.Date).OrderBy(m => m.Date).ToList();
    }

    /// <summary>
    /// Moves a meeting: a real event on the new date and a "moved away" marker on the old one.
    /// With equal dates only the time changes. The caller saves.
    /// </summary>
    public async Task MoveAsync(
        HomeGroupEntity group, DateOnly from, DateOnly to, TimeOnly? time, bool movePlan, bool moveAttendance)
    {
        var overrides = await db.CalendarEvents
            .Where(e => e.HomeGroupId == group.Id && e.Type == CalendarEventType.HomeGroup
                && !e.IsRecurring && (e.Date == from || e.Date == to))
            .ToListAsync();
        var fromEvent = overrides.FirstOrDefault(e => e.Date == from);
        var toEvent = overrides.FirstOrDefault(e => e.Date == to);

        var groupStart = ParseTime(group.MeetingTime);
        var groupEnd = ParseTime(group.MeetingEndTime);
        var start = time ?? groupStart;
        var end = start.HasValue && groupStart.HasValue && groupEnd.HasValue
            ? start.Value.Add(groupEnd.Value - groupStart.Value)
            : groupEnd;

        if (toEvent is null)
        {
            toEvent = new CalendarEvent
            {
                Type = CalendarEventType.HomeGroup,
                HomeGroupId = group.Id,
                Date = to,
                Title = group.Name,
            };
            db.CalendarEvents.Add(toEvent);
        }
        toEvent.IsHomeGroupMeeting = true;
        toEvent.StartTime = start;
        toEvent.EndTime = end;
        toEvent.MovedToDate = null;

        if (from == to) return;

        toEvent.MovedFromDate = from;
        if (fromEvent is null)
        {
            fromEvent = new CalendarEvent
            {
                Type = CalendarEventType.HomeGroup,
                HomeGroupId = group.Id,
                Date = from,
                Title = group.Name,
            };
            db.CalendarEvents.Add(fromEvent);
        }
        else if (fromEvent.IsHomeGroupMeeting != false)
        {
            toEvent.RoomId ??= fromEvent.RoomId;
        }
        fromEvent.IsHomeGroupMeeting = false;
        fromEvent.MovedToDate = to;
        fromEvent.MovedFromDate = null;
        fromEvent.RoomId = null;

        if (movePlan) await MovePlanAsync(group.Id, from, to);
        if (moveAttendance) await MoveAttendanceAsync(group.Id, from, to);
    }

    private async Task MovePlanAsync(long groupId, DateOnly from, DateOnly to)
    {
        var fromStr = from.ToString("yyyy-MM-dd");
        var toStr = to.ToString("yyyy-MM-dd");
        var plan = await db.MeetingPlans.FirstOrDefaultAsync(p => p.HomeGroupId == groupId && p.MeetingDate == fromStr);
        if (plan is null) return;

        var existing = await db.MeetingPlans.Include(p => p.Blocks)
            .FirstOrDefaultAsync(p => p.HomeGroupId == groupId && p.MeetingDate == toStr);
        if (existing is not null)
        {
            db.MeetingPlanBlocks.RemoveRange(existing.Blocks);
            db.MeetingPlans.Remove(existing);
        }
        plan.MeetingDate = toStr;
        plan.OriginalMeetingDate ??= fromStr;
        plan.UpdatedAt = DateTime.UtcNow;
    }

    private async Task MoveAttendanceAsync(long groupId, DateOnly from, DateOnly to)
    {
        var records = await db.Attendances
            .Where(a => a.HomeGroupId == groupId && a.MeetingDate == from).ToListAsync();
        if (records.Count > 0)
        {
            // Clear the destination first to avoid unique-index conflicts
            db.Attendances.RemoveRange(await db.Attendances
                .Where(a => a.HomeGroupId == groupId && a.MeetingDate == to).ToListAsync());
            foreach (var a in records) a.MeetingDate = to;
        }

        var meta = await db.AttendanceMetas.FirstOrDefaultAsync(m => m.HomeGroupId == groupId && m.MeetingDate == from);
        if (meta is null) return;
        var metaAtTo = await db.AttendanceMetas.FirstOrDefaultAsync(m => m.HomeGroupId == groupId && m.MeetingDate == to);
        if (metaAtTo is not null) db.AttendanceMetas.Remove(metaAtTo);
        meta.MeetingDate = to;
    }

    /// <summary>Church, recurring and Google events overlapping a meeting. Other home groups never conflict.</summary>
    public static List<CalendarEvent> FindConflicts(IEnumerable<CalendarEvent> events, ScheduledMeeting meeting)
    {
        if (meeting.Start is not { } start) return [];
        var (mStart, mEnd) = Range(start, meeting.End);
        return events.Where(e =>
        {
            if (e.Type == CalendarEventType.HomeGroup || e.StartTime is not { } s) return false;
            if (e.IsRecurring ? e.RecurringDayOfWeek != (int)meeting.Date.DayOfWeek : e.Date != meeting.Date) return false;
            var (eStart, eEnd) = Range(s, e.EndTime);
            return eStart < mEnd && mStart < eEnd;
        }).ToList();
    }

    // Unknown end = two hours; an end at or before the start runs past midnight.
    private static (int Start, int End) Range(TimeOnly start, TimeOnly? end)
    {
        var s = start.Hour * 60 + start.Minute;
        if (end is not { } e) return (s, s + 120);
        var endMin = e.Hour * 60 + e.Minute;
        return (s, endMin > s ? endMin : endMin + 24 * 60);
    }
}

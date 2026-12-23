using Google.Apis.Auth.OAuth2;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Services;
using HomeGroup.API.Data;
using HomeGroup.API.Models.Entities;
using Microsoft.EntityFrameworkCore;

namespace HomeGroup.API.Services;

public class GoogleCalendarSyncService(AppDbContext db, IConfiguration config)
{
    // The daily job and the manual button must not run together: both would insert the same new events.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    // docker-compose passes unset variables as empty strings
    public static bool IsConfigured(IConfiguration config) =>
        !string.IsNullOrWhiteSpace(config["Google:CalendarId"])
        && !string.IsNullOrWhiteSpace(config["Google:ServiceAccountJson"]);

    public async Task<int> SyncAsync()
    {
        if (!IsConfigured(config))
            throw new InvalidOperationException("Google:CalendarId or Google:ServiceAccountJson is not configured");

        await Gate.WaitAsync();
        try
        {
            return await SyncCoreAsync();
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<int> SyncCoreAsync()
    {
        var calendarId = config["Google:CalendarId"]!;
        var serviceAccountJson = config["Google:ServiceAccountJson"]!;

        var credential = GoogleCredential
            .FromJson(serviceAccountJson)
            .CreateScoped(CalendarService.Scope.CalendarReadonly);

        var service = new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "HomeGroup CRM",
        });

        var windowStart = DateTimeOffset.UtcNow.AddMonths(-1);
        var windowEnd = DateTimeOffset.UtcNow.AddMonths(6);

        var allEvents = new List<Event>();
        string? pageToken = null;
        do
        {
            var listRequest = service.Events.List(calendarId);
            listRequest.TimeMinDateTimeOffset = windowStart;
            listRequest.TimeMaxDateTimeOffset = windowEnd;
            listRequest.SingleEvents = true;
            listRequest.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;
            listRequest.MaxResults = 2500;
            if (pageToken != null) listRequest.PageToken = pageToken;

            var response = await listRequest.ExecuteAsync();
            if (response.Items != null) allEvents.AddRange(response.Items);
            pageToken = response.NextPageToken;
        }
        while (pageToken != null);

        var existing = await db.CalendarEvents
            .Where(e => e.Type == CalendarEventType.Google)
            .ToListAsync();

        var existingByGoogleId = existing
            .Where(e => e.GoogleEventId != null)
            .GroupBy(e => e.GoogleEventId!)
            .ToDictionary(g => g.Key, g => g.First());

        var seenIds = new HashSet<string>();
        var syncedCount = 0;

        foreach (var ge in allEvents)
        {
            if (string.IsNullOrEmpty(ge.Id)) continue;
            seenIds.Add(ge.Id);

            var (date, startTime, endTime) = ParseEventTimes(ge);
            if (!date.HasValue) continue;

            if (existingByGoogleId.TryGetValue(ge.Id, out var existingEvt))
            {
                existingEvt.Title = ge.Summary ?? "Без назви";
                existingEvt.Description = ge.Description;
                existingEvt.Location = ge.Location;
                existingEvt.Date = date;
                existingEvt.StartTime = startTime;
                existingEvt.EndTime = endTime;
                existingEvt.IsRecurring = false;
            }
            else
            {
                db.CalendarEvents.Add(new CalendarEvent
                {
                    Title = ge.Summary ?? "Без назви",
                    Description = ge.Description,
                    Location = ge.Location,
                    Type = CalendarEventType.Google,
                    IsRecurring = false,
                    Date = date,
                    StartTime = startTime,
                    EndTime = endTime,
                    GoogleEventId = ge.Id,
                });
            }
            syncedCount++;
        }

        // Google returned only this window, so an older event missing from the response is not deleted there.
        var oldestCovered = DateOnly.FromDateTime(MeetingScheduleService.ToKyiv(windowStart).DateTime).AddDays(1);
        foreach (var evt in existing)
        {
            if (evt.GoogleEventId != null && evt.Date >= oldestCovered && !seenIds.Contains(evt.GoogleEventId))
                db.CalendarEvents.Remove(evt);
        }

        await db.SaveChangesAsync();
        return syncedCount;
    }

    private static (DateOnly? date, TimeOnly? startTime, TimeOnly? endTime) ParseEventTimes(Event ge)
    {
        DateOnly? date = null;
        TimeOnly? startTime = null;
        TimeOnly? endTime = null;

        if (!string.IsNullOrEmpty(ge.Start?.DateTimeRaw))
        {
            if (DateTimeOffset.TryParse(ge.Start.DateTimeRaw, out var dto))
            {
                // Google may answer in UTC or in the event's own time zone
                var local = MeetingScheduleService.ToKyiv(dto).DateTime;
                date = DateOnly.FromDateTime(local);
                startTime = TimeOnly.FromDateTime(local);
            }
        }
        else if (!string.IsNullOrEmpty(ge.Start?.Date))
        {
            date = DateOnly.Parse(ge.Start.Date);
        }

        if (!string.IsNullOrEmpty(ge.End?.DateTimeRaw))
        {
            if (DateTimeOffset.TryParse(ge.End.DateTimeRaw, out var dto))
                endTime = TimeOnly.FromDateTime(MeetingScheduleService.ToKyiv(dto).DateTime);
        }

        return (date, startTime, endTime);
    }
}

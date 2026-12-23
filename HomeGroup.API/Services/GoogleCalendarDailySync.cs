namespace HomeGroup.API.Services;

/// <summary>
/// Syncs Google Calendar shortly after start and then every day at 06:00 Kyiv time, before the
/// Telegram bot checks for schedule conflicts at 09:00. A failed sync is retried every 30 minutes.
/// </summary>
public class GoogleCalendarDailySync(
    IServiceScopeFactory scopes, IConfiguration config, ILogger<GoogleCalendarDailySync> logger) : BackgroundService
{
    private static readonly TimeOnly SyncAt = new(6, 0);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!GoogleCalendarSyncService.IsConfigured(config))
        {
            logger.LogWarning("Google Calendar is not configured, daily sync is off");
            return;
        }

        var delay = TimeSpan.FromSeconds(30);
        try
        {
            while (true)
            {
                await Task.Delay(delay, stoppingToken);
                var untilNext = UntilNextRun(MeetingScheduleService.KyivNow());
                delay = await TrySyncAsync() || untilNext < RetryAfter ? untilNext : RetryAfter;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public static TimeSpan UntilNextRun(DateTime now)
    {
        var next = now.Date + SyncAt.ToTimeSpan();
        if (next <= now) next = next.AddDays(1);
        return next - now;
    }

    private async Task<bool> TrySyncAsync()
    {
        try
        {
            using var scope = scopes.CreateScope();
            var count = await scope.ServiceProvider.GetRequiredService<GoogleCalendarSyncService>().SyncAsync();
            logger.LogInformation("Daily Google Calendar sync finished: {Count} events", count);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Daily Google Calendar sync failed");
            return false;
        }
    }
}

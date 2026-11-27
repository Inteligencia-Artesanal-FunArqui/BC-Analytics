using Microsoft.Extensions.Options;

namespace OsitoPolar.Analytics.Service.Telemetry.Application;

/// <summary>Runs rollup + retention every Telemetry:RollupIntervalMinutes.</summary>
public class TelemetryMaintenanceService(IServiceScopeFactory scopes, IOptions<TelemetryOptions> options, ILogger<TelemetryMaintenanceService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.RollupIntervalMinutes));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var maintenance = scope.ServiceProvider.GetRequiredService<TelemetryMaintenance>();
                var rolled = await maintenance.RollupAsync(stoppingToken);
                var purged = await maintenance.PurgeAsync(stoppingToken);
                logger.LogInformation("Telemetry maintenance: {Rolled} hourly rows upserted, {Purged} raw rows purged", rolled, purged);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Telemetry maintenance failed; retrying next interval");
            }
        } while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}

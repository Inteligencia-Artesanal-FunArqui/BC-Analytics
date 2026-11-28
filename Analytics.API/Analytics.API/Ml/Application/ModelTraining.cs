using System.Text.Json;
using Microsoft.Extensions.Options;
using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Infrastructure;
using OsitoPolar.Analytics.Service.Ml.Synthetic;

namespace OsitoPolar.Analytics.Service.Ml.Application;

public record TrainingSummary(
    bool RiskModelTrained, IReadOnlyDictionary<string, double> RiskMetrics, int EquipmentsTrained, int EquipmentsSkipped,
    int EquipmentsFailed, int ForecastersBeatingBaseline, double? MeanMae, double? MeanBaselineMae);

public class TrainingRun
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Status { get; set; } = "running";          // running | completed | failed
    public string Trigger { get; init; } = "manual";
    public DateTime StartedAt { get; init; }
    public DateTime? FinishedAt { get; set; }
    public TrainingSummary? Summary { get; set; }
    public string? Error { get; set; }
}

/// <summary>Trains the global risk model (synthetic labels) and one SSA forecaster per active equipment. Never on the request path.</summary>
public class ModelTrainingService(MlDataSource data, ModelStore store, ForecastService forecasts, AnomalyScanner scanner,
    ITemperatureForecaster forecaster, TimeProvider clock, IOptions<MlOptions> options, ILogger<ModelTrainingService> logger)
{
    public async Task<TrainingSummary> RunAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;

        var riskOk = false;
        IReadOnlyDictionary<string, double> riskMetrics = new Dictionary<string, double>();
        try
        {
            var units = Math.Max(12, o.RiskSyntheticUnits);
            var train = SyntheticRiskData.Generate(units, o.RiskSyntheticSeed);
            var test = SyntheticRiskData.Generate(Math.Max(6, units / 2), o.RiskSyntheticSeed + 8000);
            var result = new MaintenanceRiskTrainer().Train(train, test);
            await store.SaveAsync(null, ModelKinds.RiskClassifier, result.Model.ToBytes(), result.Metrics, null, TimeSpan.Zero, 0, ct);
            riskMetrics = result.Metrics;
            riskOk = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Risk model training failed; the rule-based fallback stays active");
        }

        int trained = 0, skipped = 0, failed = 0, beating = 0;
        double maeSum = 0, baseSum = 0;
        foreach (var id in await data.ActiveEquipmentsAsync(now.AddDays(-o.TrainingDays), o.MaxEquipmentsPerRun, ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var series = await data.LoadTemperatureSeriesAsync(id, now, o.TrainingDays, ct);
                if (!series.Sufficient || series.Count < 288) { skipped++; continue; }
                var fit = forecaster.Train(series);
                var rec = await store.SaveAsync(id, ModelKinds.SsaForecaster, fit.Blob, fit.Metrics, fit.TrainedThrough, fit.Step, fit.MaxHorizonSteps, ct);
                await forecasts.RefreshAsync(id, rec, ct);
                await scanner.ScanAsync(id, ct);
                trained++;
                if (fit.Metrics.TryGetValue("mae", out var mae) && fit.Metrics.TryGetValue("baseline_mae", out var bmae))
                {
                    maeSum += mae; baseSum += bmae;
                    if (mae <= bmae) beating++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                logger.LogError(ex, "Training failed for equipment {Equipment}", id);
            }
        }
        logger.LogInformation("ML training done: risk={Risk}, forecasters trained={Trained} skipped={Skipped} failed={Failed}", riskOk, trained, skipped, failed);
        return new TrainingSummary(riskOk, riskMetrics, trained, skipped, failed, beating,
            trained > 0 ? Math.Round(maeSum / trained, 4) : null, trained > 0 ? Math.Round(baseSum / trained, 4) : null);
    }
}

/// <summary>One training run at a time (this instance). A second trigger returns the run already in progress.</summary>
public class TrainingCoordinator(IServiceScopeFactory scopes, TimeProvider clock, IHostApplicationLifetime lifetime, ILogger<TrainingCoordinator> logger)
{
    private readonly object _gate = new();
    private TrainingRun? _current;
    private TrainingRun? _last;
    private Task _task = Task.CompletedTask;

    public TrainingRun? Last { get { lock (_gate) return _current ?? _last; } }
    public Task Completion { get { lock (_gate) return _task; } }

    public (TrainingRun Run, bool Started) Trigger(string trigger)
    {
        lock (_gate)
        {
            if (_current != null) return (_current, false);
            var run = new TrainingRun { Trigger = trigger, StartedAt = clock.GetUtcNow().UtcDateTime };
            _current = run;
            _task = Task.Run(() => ExecuteAsync(run));
            return (run, true);
        }
    }

    private async Task ExecuteAsync(TrainingRun run)
    {
        try
        {
            using var scope = scopes.CreateScope();
            run.Summary = await scope.ServiceProvider.GetRequiredService<ModelTrainingService>().RunAsync(lifetime.ApplicationStopping);
            run.Status = "completed";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ML training run {Run} failed", run.Id);
            run.Status = "failed";
            run.Error = ex.Message;
        }
        finally
        {
            run.FinishedAt = clock.GetUtcNow().UtcDateTime;
            lock (_gate) { _last = run; _current = null; }
        }
    }
}

/// <summary>Nightly (ML:TrainingAtUtc) or interval-based (ML:TrainingIntervalHours) training trigger.</summary>
public class ModelTrainingHostedService(TrainingCoordinator coordinator, TimeProvider clock, IOptions<MlOptions> options, ILogger<ModelTrainingHostedService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.TrainingEnabled) { logger.LogInformation("ML training disabled (ML:TrainingEnabled=false)"); return; }
        try
        {
            if (o.TrainOnStartup)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                coordinator.Trigger("startup");
            }
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = NextDelay(clock.GetUtcNow().UtcDateTime, o);
                logger.LogInformation("Next ML training in {Delay}", delay);
                await Task.Delay(delay, stoppingToken);
                coordinator.Trigger("scheduled");
            }
        }
        catch (OperationCanceledException) { }
    }

    public static TimeSpan NextDelay(DateTime utcNow, MlOptions o)
    {
        if (TimeSpan.TryParse(o.TrainingAtUtc, out var at))
        {
            var next = utcNow.Date + at;
            if (next <= utcNow) next = next.AddDays(1);
            return next - utcNow;
        }
        return TimeSpan.FromHours(Math.Max(1, o.TrainingIntervalHours));
    }
}

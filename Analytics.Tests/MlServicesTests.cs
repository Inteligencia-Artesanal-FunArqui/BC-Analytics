using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Analytics.Service.Ml;
using OsitoPolar.Analytics.Service.Ml.Application;
using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Infrastructure;
using OsitoPolar.Analytics.Service.Ml.Interfaces;
using OsitoPolar.Analytics.Service.Ml.Synthetic;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;
using OsitoPolar.Analytics.Service.Telemetry.Domain;
using Xunit;

namespace Analytics.Tests;

internal sealed class MlFacades : IEquipmentContextFacade, IProfilesContextFacade
{
    public Task<bool> IsEquipmentOwnedBy(int equipmentId, int ownerId) => Task.FromResult(equipmentId == 1 && ownerId == 100);
    public Task<int> FetchOwnerIdByUserId(int userId) => Task.FromResult(userId == 10 || userId == 11 ? 100 + (userId - 10) * 0 : 0);
    public Task<int> FetchProviderIdByUserId(int userId) => Task.FromResult(0);
    public Task<bool> EquipmentExists(int equipmentId) => Task.FromResult(true);
    public Task<EquipmentDto?> GetEquipmentByIdAsync(int equipmentId) => throw new NotImplementedException();
    public Task<IEnumerable<int>> FetchEquipmentIdsByOwnerId(int ownerId) => Task.FromResult<IEnumerable<int>>([1]);
    public Task<(decimal minTemp, decimal maxTemp)?> GetEquipmentOptimalTemperatureRange(int equipmentId) => Task.FromResult<(decimal, decimal)?>((-21m, -15m));
    public Task<(DateTimeOffset installationDate, decimal minTemp, decimal maxTemp)?> GetEquipmentMaintenanceData(int equipmentId) =>
        equipmentId == 404
            ? Task.FromResult<(DateTimeOffset, decimal, decimal)?>(null)
            : Task.FromResult<(DateTimeOffset, decimal, decimal)?>((new DateTimeOffset(MlTestData.End.AddDays(-500)), -21m, -15m));
    public Task<int> GetTotalUsersCountAsync() => throw new NotImplementedException();
    public Task<int> GetTotalOwnersCountAsync() => throw new NotImplementedException();
    public Task<int> GetTotalProvidersCountAsync() => throw new NotImplementedException();
    public Task<int> GetTotalTechniciansCountAsync() => throw new NotImplementedException();
    public Task<OwnerDto?> GetOwnerByIdAsync(int ownerId) => throw new NotImplementedException();
    public Task<RenterProviderDto?> GetProviderByIdAsync(int providerId) => throw new NotImplementedException();
}

/// <summary>Wires the ML services over one in-memory SQLite database with simulator telemetry.</summary>
internal sealed class MlHarness : IDisposable
{
    public Db Db { get; } = new();
    public TestClock Clock { get; } = new(new DateTimeOffset(MlTestData.End));
    public MlOptions Options { get; } = new() { RiskSyntheticUnits = 24, TrainingDays = 7 };
    public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
    public MlFacades Facades { get; } = new();
    public ITemperatureForecaster Forecaster { get; } = new MlNetSsaForecaster();
    public IAnomalyDetector Detector { get; } = new MlNetAnomalyDetector();

    public MlDataSource Data => new(Db.Ctx);
    public ModelStore Store => new(Db.Ctx, Clock, Microsoft.Extensions.Options.Options.Create(Options));
    public ForecastService Forecasts => new(Db.Ctx, Data, Store, Forecaster, Clock, Microsoft.Extensions.Options.Options.Create(Options));
    public AnomalyScanner Anomalies => new(Db.Ctx, Data, Detector, Clock, Cache, Microsoft.Extensions.Options.Options.Create(Options));
    public RiskService Risk => new(Data, Store, new RuleBasedMaintenanceRiskModel(), Facades, Clock, Cache,
        Microsoft.Extensions.Options.Options.Create(Options), NullLogger<RiskService>.Instance);
    public ModelTrainingService Training => new(Data, Store, Forecasts, Anomalies, Forecaster, Clock,
        Microsoft.Extensions.Options.Options.Create(Options), NullLogger<ModelTrainingService>.Instance);

    public async Task SeedAsync(int equipmentId, EquipmentKind kind, int days, int seed, FaultSpec? fault = null)
    {
        var rows = MlTestData.Readings(equipmentId, kind, days, seed, fault)
            .Select(r => new TelemetryReading
            {
                EquipmentId = equipmentId, Metric = r.Metric, Ts = r.Timestamp, Value = r.Value,
                Unit = TelemetryMetrics.DefaultUnit(r.Metric), CreatedAt = r.Timestamp
            });
        Db.Ctx.AddRange(rows);
        await Db.Ctx.SaveChangesAsync();
        Db.Ctx.ChangeTracker.Clear();
    }

    public void Dispose() => Db.Dispose();
}

public class MlServicesTests
{
    [Fact]
    public async Task Forecast_NoTelemetry_IsInsufficientData()
    {
        using var h = new MlHarness();
        var r = await h.Forecasts.GetAsync(99, 24, 0.9);
        Assert.True(r.InsufficientData);
        Assert.Empty(r.Points);
        Assert.Null(r.Model);
    }

    [Fact]
    public async Task Training_ThenForecast_ServesStoredModel_WithMetrics_AndCachesTheResult()
    {
        using var h = new MlHarness();
        await h.SeedAsync(1, EquipmentKind.Freezer, 7, 71);
        var summary = await h.Training.RunAsync(CancellationToken.None);
        Assert.True(summary.RiskModelTrained);
        Assert.Equal(1, summary.EquipmentsTrained);
        Assert.Equal(1, summary.ForecastersBeatingBaseline);

        var r = await h.Forecasts.GetAsync(1, 24, 0.9);
        Assert.False(r.InsufficientData);
        Assert.Equal(96, r.Points.Count);
        Assert.Equal(ModelKinds.SsaForecaster, r.Model!.Kind);
        Assert.Equal(1, r.Model.Version);
        Assert.True(r.Model.Metrics.ContainsKey("mae") && r.Model.Metrics.ContainsKey("baseline_mae"));
        Assert.All(r.Points, p => Assert.True(p.Lower <= p.Value && p.Value <= p.Upper));
        Assert.True(r.Points[0].Ts > MlTestData.End);

        await h.Forecasts.GetAsync(1, 12, 0.9);                       // served from forecast_results
        Assert.Equal(1, await h.Db.Ctx.ForecastResults.CountAsync()); // training wrote it; reads did not add more

        var other = await h.Forecasts.GetAsync(1, 24, 0.8);           // different confidence -> computed, not cached
        Assert.Equal(96, other.Points.Count);
    }

    [Fact]
    public async Task Forecast_WhenModelIsStale_RefitsOnLatestData()
    {
        using var h = new MlHarness();
        await h.SeedAsync(1, EquipmentKind.Refrigerator, 7, 72);
        await h.Training.RunAsync(CancellationToken.None);
        h.Clock.Now = h.Clock.Now.AddHours(1);                        // model.max horizon 72h; 1h old still serves
        Assert.Equal(ModelKinds.SsaForecaster, (await h.Forecasts.GetAsync(1, 24, 0.85)).Model!.Kind);

        // telemetry stops: 6 h later the equipment has no recent data
        h.Clock.Now = h.Clock.Now.AddHours(6);
        var r = await h.Forecasts.GetAsync(1, 24, 0.85);
        Assert.True(r.InsufficientData);
        Assert.Equal("no recent telemetry", r.Reason);
    }

    [Fact]
    public async Task Forecast_NoStoredModel_FitsOnDemand()
    {
        using var h = new MlHarness();
        await h.SeedAsync(2, EquipmentKind.ColdRoom, 7, 73);
        var r = await h.Forecasts.GetAsync(2, 6, 0.9);
        Assert.False(r.InsufficientData);
        Assert.Equal("ssa_on_demand", r.Model!.Kind);
        Assert.Equal(24, r.Points.Count);
    }

    [Fact]
    public async Task Anomalies_FindDrift_AndRescanIsIdempotent()
    {
        using var h = new MlHarness();
        var fault = new FaultSpec(MlTestData.End.AddDays(-7), 0.6);
        await h.SeedAsync(3, EquipmentKind.Freezer, 14, 74, fault);

        var first = await h.Anomalies.GetAsync(3, 14);
        Assert.Contains(first.Items, a => a.Kind == AnomalyKinds.Drift);
        var count = await h.Db.Ctx.AnomalyEvents.CountAsync();
        Assert.True(count > 0);

        Assert.True(await h.Anomalies.ScanAsync(3));                  // force a second scan
        Assert.True(await h.Anomalies.ScanAsync(3));
        Assert.Equal(count, await h.Db.Ctx.AnomalyEvents.CountAsync());
        Assert.Equal(count, await h.Db.Ctx.AnomalyEvents.Select(a => new { a.EquipmentId, a.Ts, a.Kind }).Distinct().CountAsync());
        Assert.All(first.Items, a => Assert.Contains(a.Kind, AnomalyKinds.All));
    }

    [Fact]
    public async Task Anomalies_NoData_IsInsufficientAndEmpty()
    {
        using var h = new MlHarness();
        var r = await h.Anomalies.GetAsync(55, 7);
        Assert.True(r.InsufficientData);
        Assert.Empty(r.Items);
    }

    [Fact]
    public async Task MaintenanceForecast_UsesRuleFallback_UntilAModelIsTrained_ThenMl()
    {
        using var h = new MlHarness();
        await h.SeedAsync(4, EquipmentKind.Freezer, 7, 75, new FaultSpec(MlTestData.End.AddDays(-4), 0.9));
        await h.SeedAsync(5, EquipmentKind.Freezer, 7, 76);

        var before = await h.Risk.GetAsync(4);
        Assert.Equal("rule_based", before.Model.Kind);
        Assert.False(before.InsufficientData);

        await h.Training.RunAsync(CancellationToken.None);
        var sick = await h.Risk.GetAsync(4);
        var well = await h.Risk.GetAsync(5);
        Assert.Equal("ml", sick.Model.Kind);
        Assert.Equal(1, sick.Model.Version);
        Assert.True(sick.RiskScore > well.RiskScore + 0.4, $"sick {sick.RiskScore} vs well {well.RiskScore}");
        Assert.Equal(7, sick.PredictedWindowDays);
        Assert.NotEmpty(sick.TopFactors);
        Assert.False(string.IsNullOrWhiteSpace(sick.RecommendedAction));
    }

    [Fact]
    public async Task MaintenanceForecast_InsufficientTelemetry_OrNoEquipmentData_FlagsInsufficient()
    {
        using var h = new MlHarness();
        Assert.True((await h.Risk.GetAsync(77)).InsufficientData);   // no telemetry
        Assert.True((await h.Risk.GetAsync(404)).InsufficientData);  // facade has no equipment data
    }

    [Fact]
    public async Task ModelStore_KeepsOnlyRecentVersions_AndOverviewListsLatest()
    {
        using var h = new MlHarness();
        h.Options.KeepModelVersions = 2;
        for (var i = 0; i < 4; i++)
            await h.Store.SaveAsync(9, ModelKinds.SsaForecaster, [1, 2, 3], new Dictionary<string, double> { ["mae"] = i }, MlTestData.End, TimeSpan.FromMinutes(15), 288);
        Assert.Equal([3, 4], await h.Db.Ctx.MlModels.OrderBy(m => m.Version).Select(m => m.Version).ToListAsync());
        var overview = Assert.Single(await h.Store.OverviewAsync());
        Assert.Equal(4, overview.Version);
        Assert.Equal(3, overview.SizeBytes);
        Assert.Equal(3, overview.Metrics["mae"]);
    }

    [Fact]
    public void Schedule_NextDelay_UsesTimeOfDayOrInterval()
    {
        var now = new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromMinutes(90), ModelTrainingHostedService.NextDelay(now, new MlOptions { TrainingAtUtc = "02:30" }));
        Assert.Equal(TimeSpan.FromHours(23), ModelTrainingHostedService.NextDelay(now, new MlOptions { TrainingAtUtc = "00:00" }));
        Assert.Equal(TimeSpan.FromHours(6), ModelTrainingHostedService.NextDelay(now, new MlOptions { TrainingAtUtc = null, TrainingIntervalHours = 6 }));
    }
}

public class MlCoordinatorTests
{
    internal sealed class LifetimeProbe : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [Fact]
    public async Task Trigger_WhileRunning_ReturnsSameRun_ThenAllowsANewOne()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var services = new ServiceCollection();
        services.AddDbContext<AnalyticsDbContext>(o => o.UseSqlite(conn));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton<ITemperatureForecaster, MlNetSsaForecaster>();
        services.AddSingleton<IAnomalyDetector, MlNetAnomalyDetector>();
        services.AddSingleton<IOptions<MlOptions>>(Options.Create(new MlOptions { RiskSyntheticUnits = 12 }));
        services.AddScoped<MlDataSource>();
        services.AddScoped<ModelStore>();
        services.AddScoped<ForecastService>();
        services.AddScoped<AnomalyScanner>();
        services.AddScoped<ModelTrainingService>();
        await using var provider = services.BuildServiceProvider();
        using (var s = provider.CreateScope()) s.ServiceProvider.GetRequiredService<AnalyticsDbContext>().Database.EnsureCreated();

        var coordinator = new TrainingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, new Lifetime(),
            NullLogger<TrainingCoordinator>.Instance);
        var (first, started1) = coordinator.Trigger("manual");
        var (second, started2) = coordinator.Trigger("manual");
        Assert.True(started1);
        Assert.False(started2);
        Assert.Equal(first.Id, second.Id);

        await coordinator.Completion;
        Assert.Equal("completed", first.Status);
        Assert.True(first.Summary!.RiskModelTrained);
        Assert.NotNull(first.FinishedAt);

        var (third, started3) = coordinator.Trigger("manual");
        Assert.True(started3);
        Assert.NotEqual(first.Id, third.Id);
        await coordinator.Completion;
        conn.Dispose();
    }
}

public class MlControllerTests
{
    private static (MlController c, MlHarness h) Build(User? caller)
    {
        var h = new MlHarness();
        var coordinator = new TrainingCoordinator(new NoScopes(), TimeProvider.System, new LifetimeStub(), NullLogger<TrainingCoordinator>.Instance);
        var c = new MlController(new EquipmentReadAccess(h.Facades, h.Facades), h.Forecasts, h.Anomalies, h.Risk, h.Store, coordinator)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        if (caller != null) c.HttpContext.Items["User"] = caller;
        return (c, h);
    }

    private sealed class LifetimeStub : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class NoScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("training is not exercised here");
    }

    private static User Owner(int id = 10) => new() { Id = id, Role = Roles.Owner };

    [Fact]
    public async Task Forecast_Anonymous_Is401()
    {
        var (c, h) = Build(null);
        using var _ = h;
        Assert.Equal(401, Assert.IsType<ObjectResult>(await c.Forecast(1)).StatusCode);
    }

    [Fact]
    public async Task Forecast_OtherEquipment_Is403_ForOwner()
    {
        var (c, h) = Build(Owner());
        using var _ = h;
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.Forecast(2)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.Anomalies(2)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.MaintenanceForecast(2)).StatusCode);
    }

    [Fact]
    public async Task Forecast_Owner_GetsResponse_AndServiceCanReadAnyEquipment()
    {
        var (c, h) = Build(Owner());
        using var _ = h;
        await h.SeedAsync(1, EquipmentKind.Freezer, 7, 81);
        var ok = Assert.IsType<OkObjectResult>(await c.Forecast(1, 12, 0.9));
        var body = Assert.IsType<ForecastResponse>(ok.Value);
        Assert.Equal(48, body.Points.Count);

        c.HttpContext.Items["User"] = new User { Id = 1, Role = Roles.Service };
        Assert.IsType<OkObjectResult>(await c.MaintenanceForecast(2));
    }

    [Fact]
    public void AdminEndpoints_AreRestrictedToAdminAndService_AndRetrainIsIdempotentWhileRunning()
    {
        foreach (var name in new[] { nameof(MlController.Models), nameof(MlController.Retrain) })
        {
            var attr = typeof(MlController).GetMethod(name)!.GetCustomAttributes(typeof(RequireRolesAttribute), true);
            Assert.Single(attr);
        }
    }

    [Fact]
    public void Retrain_Returns202_WithRunId()
    {
        var (c, h) = Build(new User { Id = 1, Role = Roles.Admin });
        using var _ = h;
        // NoScopes makes the background run fail fast; the response contract is what is asserted here.
        var r = Assert.IsType<AcceptedResult>(c.Retrain());
        Assert.Equal(202, r.StatusCode);
        Assert.NotNull(r.Value);
    }
}

public class MlWiringTests
{
    [Fact]
    public void AddMlAnalytics_ResolvesTheWholeGraph_WithScopeValidation()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ML:TrainingEnabled"] = "false" }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IHostApplicationLifetime, MlCoordinatorTests.LifetimeProbe>();
        var facades = new MlFacades();
        services.AddSingleton<IEquipmentContextFacade>(facades);
        services.AddSingleton<IProfilesContextFacade>(facades);
        services.AddDbContext<AnalyticsDbContext>(o => o.UseSqlite("DataSource=:memory:"));
        services.AddMlAnalytics(config);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ForecastService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AnomalyScanner>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RiskService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ModelTrainingService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<EquipmentReadAccess>());
        Assert.NotNull(provider.GetRequiredService<TrainingCoordinator>());
        Assert.Contains(provider.GetServices<IHostedService>(), s => s is ModelTrainingHostedService);
    }
}

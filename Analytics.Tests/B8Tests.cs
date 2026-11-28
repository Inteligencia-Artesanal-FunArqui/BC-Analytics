using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OsitoPolar.Analytics.Service.Domain.Model.ValueObjects;
using OsitoPolar.Analytics.Service.Interfaces.REST;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;
using OsitoPolar.Analytics.Service.Telemetry.Application;
using OsitoPolar.Analytics.Service.Telemetry.Domain;
using OsitoPolar.Analytics.Service.Telemetry.Interfaces;
using OsitoPolar.Shared.Events.Events;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using Xunit;

namespace Analytics.Tests;

internal sealed class FakeObservedPublisher : ITemperatureObservedPublisher
{
    public List<EquipmentTemperatureObserved> Sent = new();
    public bool Fail;
    public Task PublishAsync(IReadOnlyList<EquipmentTemperatureObserved> events, CancellationToken ct = default)
    {
        if (Fail) throw new InvalidOperationException("bus down");
        Sent.AddRange(events);
        return Task.CompletedTask;
    }
}

internal sealed class AllowAllFacades : IEquipmentContextFacade, IProfilesContextFacade
{
    public Task<bool> IsEquipmentOwnedBy(int equipmentId, int ownerId) => Task.FromResult(true);
    public Task<int> FetchOwnerIdByUserId(int userId) => Task.FromResult(100);
    public Task<int> FetchProviderIdByUserId(int userId) => Task.FromResult(0);
    public Task<bool> EquipmentExists(int equipmentId) => Task.FromResult(true);
    public Task<EquipmentDto?> GetEquipmentByIdAsync(int equipmentId) => throw new NotImplementedException();
    public Task<IEnumerable<int>> FetchEquipmentIdsByOwnerId(int ownerId) => Task.FromResult<IEnumerable<int>>([1]);
    public Task<(decimal minTemp, decimal maxTemp)?> GetEquipmentOptimalTemperatureRange(int equipmentId) => throw new NotImplementedException();
    public Task<(DateTimeOffset installationDate, decimal minTemp, decimal maxTemp)?> GetEquipmentMaintenanceData(int equipmentId) => throw new NotImplementedException();
    public Task<int> GetTotalUsersCountAsync() => throw new NotImplementedException();
    public Task<int> GetTotalOwnersCountAsync() => throw new NotImplementedException();
    public Task<int> GetTotalProvidersCountAsync() => throw new NotImplementedException();
    public Task<int> GetTotalTechniciansCountAsync() => throw new NotImplementedException();
    public Task<OwnerDto?> GetOwnerByIdAsync(int ownerId) => throw new NotImplementedException();
    public Task<RenterProviderDto?> GetProviderByIdAsync(int providerId) => throw new NotImplementedException();
}

public class TemperatureObservedPublishingTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    private static (TelemetryController c, FakeObservedPublisher pub, Db db) Build()
    {
        var db = new Db(); var pub = new FakeObservedPublisher();
        var f = new AllowAllFacades();
        var access = new TelemetryAccess(f, f, new MemoryCache(new MemoryCacheOptions()));
        var ingest = new TelemetryIngestionService(db.Ctx, Options.Create(new TelemetryOptions()), new TestClock(Now));
        var c = new TelemetryController(ingest, access, Options.Create(new TelemetryOptions()), pub)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        c.HttpContext.Items["User"] = new User { Id = 1, Role = Roles.Service };
        return (c, pub, db);
    }

    private static ReadingInput T(int eq, double v, int minutesAgo, string metric = "temperature") =>
        new(eq, metric, v, null, Now.AddMinutes(-minutesAgo), null);

    [Fact]
    public async Task Batch_PublishesOneLatestTemperaturePerEquipment()
    {
        var (c, pub, db) = Build(); using var _ = db;
        var r = Assert.IsType<ObjectResult>(await c.IngestBatch([
            T(1, -18, 10), T(1, -15, 2), T(1, -17, 6), T(2, -4, 3), T(2, 0.4, 1, "energy")]));
        Assert.Equal(202, r.StatusCode);
        Assert.Equal(2, pub.Sent.Count);
        var e1 = pub.Sent.Single(e => e.EquipmentId == 1);
        Assert.Equal(-15, e1.Temperature);
        Assert.Equal(Now.UtcDateTime.AddMinutes(-2), e1.ObservedAt);
        Assert.Equal(-4, pub.Sent.Single(e => e.EquipmentId == 2).Temperature);
    }

    [Fact]
    public async Task Batch_WithoutTemperatureOrOnlyDuplicates_PublishesNothing()
    {
        var (c, pub, db) = Build(); using var _ = db;
        await c.IngestBatch([T(1, 0.4, 1, "energy")]);
        Assert.Empty(pub.Sent);
        await c.IngestBatch([T(1, -18, 5)]);
        pub.Sent.Clear();
        await c.IngestBatch([T(1, -18, 5)]); // replay: duplicate, not accepted
        Assert.Empty(pub.Sent);
    }

    [Fact]
    public async Task SingleIngest_AlsoPublishes()
    {
        var (c, pub, db) = Build(); using var _ = db;
        await c.IngestOne(1, T(1, -16, 1));
        Assert.Equal(-16, Assert.Single(pub.Sent).Temperature);
    }

    [Fact]
    public async Task PublishFailure_DoesNotFailTheIngest()
    {
        var (c, pub, db) = Build(); using var _ = db;
        pub.Fail = true;
        var r = Assert.IsType<ObjectResult>(await c.IngestBatch([T(1, -18, 1)]));
        Assert.Equal(202, r.StatusCode);
        Assert.Equal(1, Assert.IsType<IngestResult>(r.Value).Accepted);
    }
}

public class HealthAndCostsFromTelemetryTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    private static (AdvancedAnalyticsController c, Db db) Build()
    {
        var db = new Db(); var f = new AllowAllFacades();
        var c = new AdvancedAnalyticsController(new TelemetrySeriesSource(db.Ctx, new TestClock(Now)), f, f)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        c.HttpContext.Items["User"] = new User { Id = 10, Role = Roles.Owner };
        return (c, db);
    }

    private static void SeedTemps(Db db, int eq, int count)
    {
        for (var i = 0; i < count; i++)
            db.Ctx.Add(new TelemetryReading { EquipmentId = eq, Metric = "temperature", Ts = Now.UtcDateTime.AddHours(-i - 1),
                Value = -18 + (i % 3), Unit = "celsius", CreatedAt = Now.UtcDateTime });
        db.Ctx.SaveChanges();
    }

    [Fact]
    public async Task Health_UsesTelemetryReadings_NotLegacyTables()
    {
        var (c, db) = Build(); using var _ = db;
        SeedTemps(db, 2, 12);
        var health = Assert.IsType<EquipmentHealth>(Assert.IsType<OkObjectResult>(await c.GetEquipmentHealth(2, 7)).Value);
        Assert.Equal(12, health.ReadingsAnalyzed);
        Assert.True(health.HealthScore > 0);
    }

    [Fact]
    public async Task Health_IgnoresOtherEquipmentAndOldReadings()
    {
        var (c, db) = Build(); using var _ = db;
        SeedTemps(db, 2, 6);
        SeedTemps(db, 3, 20);
        db.Ctx.Add(new TelemetryReading { EquipmentId = 2, Metric = "temperature", Ts = Now.UtcDateTime.AddDays(-30), Value = 5, Unit = "celsius", CreatedAt = Now.UtcDateTime });
        db.Ctx.SaveChanges();
        var health = Assert.IsType<EquipmentHealth>(Assert.IsType<OkObjectResult>(await c.GetEquipmentHealth(2, 7)).Value);
        Assert.Equal(6, health.ReadingsAnalyzed);
    }

    [Fact]
    public async Task Costs_SumsHourlyEnergy_ForCurrentAndPreviousPeriod()
    {
        var (c, db) = Build(); using var _ = db;
        // current 30 days: 2 + 3 kWh; previous 30 days: 4 kWh
        db.Ctx.AddRange(
            new TelemetryHourly { EquipmentId = 2, Metric = "energy", Hour = Now.UtcDateTime.AddDays(-1).Date, Avg = 1, Min = 1, Max = 1, Count = 2 },
            new TelemetryHourly { EquipmentId = 2, Metric = "energy", Hour = Now.UtcDateTime.AddDays(-3).Date, Avg = 1.5, Min = 1, Max = 2, Count = 2 },
            new TelemetryHourly { EquipmentId = 2, Metric = "energy", Hour = Now.UtcDateTime.AddDays(-40).Date, Avg = 2, Min = 2, Max = 2, Count = 2 },
            new TelemetryHourly { EquipmentId = 9, Metric = "energy", Hour = Now.UtcDateTime.AddDays(-1).Date, Avg = 9, Min = 9, Max = 9, Count = 9 });
        db.Ctx.SaveChanges();
        var cost = Assert.IsType<CostAnalysis>(Assert.IsType<OkObjectResult>(await c.GetCostAnalysis(2, 30, 1m)).Value);
        Assert.Equal(5m, cost.CurrentMonthCost);
        Assert.Equal(4m, cost.PreviousMonthCost);
    }

    [Fact]
    public async Task NoTelemetry_ReturnsEmptyHealth_Not500()
    {
        var (c, db) = Build(); using var _ = db;
        var health = Assert.IsType<EquipmentHealth>(Assert.IsType<OkObjectResult>(await c.GetEquipmentHealth(2, 7)).Value);
        Assert.Equal(0, health.ReadingsAnalyzed);
    }
}

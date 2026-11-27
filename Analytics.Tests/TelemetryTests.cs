using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;
using OsitoPolar.Analytics.Service.Telemetry.Application;
using OsitoPolar.Analytics.Service.Telemetry.Domain;
using OsitoPolar.Analytics.Service.Telemetry.Interfaces;
using Xunit;

namespace Analytics.Tests;

internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class Db : IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    public AnalyticsDbContext Ctx { get; }

    public Db()
    {
        _conn.Open();
        Ctx = new AnalyticsDbContext(new DbContextOptionsBuilder<AnalyticsDbContext>().UseSqlite(_conn).Options);
        Ctx.Database.EnsureCreated();
    }

    public AnalyticsDbContext Fresh() =>
        new(new DbContextOptionsBuilder<AnalyticsDbContext>().UseSqlite(_conn).Options);

    public void Dispose() { Ctx.Dispose(); _conn.Dispose(); }
}

public class TelemetryValidationTests
{
    private static readonly DateTime Now = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TelemetryOptions Opt = new();

    private static ReadingInput Ok(string metric = "temperature", double value = -18, DateTimeOffset? ts = null) =>
        new(1, metric, value, "celsius", ts ?? new DateTimeOffset(Now.AddMinutes(-1)), null);

    [Fact] public void Valid_Passes() => Assert.Null(TelemetryValidator.Validate(Ok(), Now, Opt));

    [Theory]
    [InlineData("humidity")]
    [InlineData("")]
    [InlineData(null)]
    public void UnknownMetric_Rejected(string? metric) =>
        Assert.NotNull(TelemetryValidator.Validate(Ok() with { Metric = metric }, Now, Opt));

    [Fact] public void MissingTimestamp_Rejected() =>
        Assert.NotNull(TelemetryValidator.Validate(Ok() with { Timestamp = null }, Now, Opt));

    [Fact] public void MissingValue_Rejected() =>
        Assert.NotNull(TelemetryValidator.Validate(Ok() with { Value = null }, Now, Opt));

    [Fact] public void FutureBeyondSkew_Rejected() =>
        Assert.NotNull(TelemetryValidator.Validate(Ok(ts: new DateTimeOffset(Now.AddMinutes(6))), Now, Opt));

    [Fact] public void FutureWithinSkew_Accepted() =>
        Assert.Null(TelemetryValidator.Validate(Ok(ts: new DateTimeOffset(Now.AddMinutes(4))), Now, Opt));

    [Theory]
    [InlineData("temperature", 500)]
    [InlineData("temperature", -200)]
    [InlineData("energy", -1)]
    [InlineData("door_open", 2)]
    [InlineData("defrost", -1)]
    public void ValueOutOfRange_Rejected(string metric, double v) =>
        Assert.NotNull(TelemetryValidator.Validate(Ok(metric, v), Now, Opt));

    [Fact] public void NaN_Rejected() =>
        Assert.NotNull(TelemetryValidator.Validate(Ok(value: double.NaN), Now, Opt));
}

public class TelemetryIngestionTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    private static TelemetryIngestionService Svc(Db db, TestClock? clock = null) =>
        new(db.Ctx, Options.Create(new TelemetryOptions()), clock ?? new TestClock(Now));

    private static ReadingInput R(int eq, string metric, double v, DateTimeOffset ts) =>
        new(eq, metric, v, null, ts, null);

    [Fact]
    public async Task Stores_Readings_WithDefaultUnit_AndUtc()
    {
        using var db = new Db();
        var res = await Svc(db).IngestAsync([R(1, "temperature", -18.2, Now.AddMinutes(-5).ToOffset(TimeSpan.FromHours(-5)))]);
        Assert.Equal(1, res.Accepted);
        var row = db.Fresh().Set<TelemetryReading>().Single();
        Assert.Equal("celsius", row.Unit);
        Assert.Equal(Now.AddMinutes(-5).UtcDateTime, row.Ts);
    }

    [Fact]
    public async Task Replay_IsIdempotent_CountsDuplicates()
    {
        using var db = new Db();
        var batch = new[] { R(1, "temperature", -18, Now.AddMinutes(-5)), R(1, "energy", 0.4, Now.AddMinutes(-5)) };
        await Svc(db).IngestAsync(batch);
        var again = await Svc(db).IngestAsync(batch);
        Assert.Equal(0, again.Accepted);
        Assert.Equal(2, again.Duplicates);
        Assert.Equal(2, db.Fresh().Set<TelemetryReading>().Count());
    }

    [Fact]
    public async Task DuplicatesInsideOneBatch_AreIgnored()
    {
        using var db = new Db();
        var ts = Now.AddMinutes(-1);
        var res = await Svc(db).IngestAsync([R(1, "temperature", -18, ts), R(1, "temperature", -17, ts)]);
        Assert.Equal(1, res.Accepted);
        Assert.Equal(1, res.Duplicates);
    }

    [Fact]
    public async Task SameTimestamp_DifferentMetricOrEquipment_AreDistinct()
    {
        using var db = new Db();
        var ts = Now.AddMinutes(-1);
        var res = await Svc(db).IngestAsync([R(1, "temperature", -18, ts), R(1, "energy", 1, ts), R(2, "temperature", 4, ts)]);
        Assert.Equal(3, res.Accepted);
    }

    [Fact]
    public async Task InvalidItems_AreRejectedWithIndex_ValidOnesStored()
    {
        using var db = new Db();
        var res = await Svc(db).IngestAsync([
            R(1, "temperature", -18, Now.AddMinutes(-1)),
            R(1, "temperature", 999, Now.AddMinutes(-2)),
            R(1, "bogus", 1, Now.AddMinutes(-3))]);
        Assert.Equal(1, res.Accepted);
        Assert.Equal([1, 2], res.Rejected.Select(r => r.Index).ToArray());
    }

    [Fact]
    public async Task UniqueIndex_ExistsOnKey()
    {
        using var db = new Db();
        db.Ctx.Add(new TelemetryReading { EquipmentId = 1, Metric = "temperature", Ts = Now.UtcDateTime, Value = 1, Unit = "celsius" });
        db.Ctx.Add(new TelemetryReading { EquipmentId = 1, Metric = "temperature", Ts = Now.UtcDateTime, Value = 2, Unit = "celsius" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.Ctx.SaveChangesAsync());
    }
}

public class TelemetryMaintenanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 30, 0, TimeSpan.Zero);

    private static async Task Seed(Db db, int eq, string metric, DateTime ts, double v)
    {
        db.Ctx.Add(new TelemetryReading { EquipmentId = eq, Metric = metric, Ts = ts, Value = v, Unit = "u", CreatedAt = Now.UtcDateTime });
        await db.Ctx.SaveChangesAsync();
    }

    private static TelemetryMaintenance M(Db db, TelemetryOptions? o = null) =>
        new(db.Ctx, Options.Create(o ?? new TelemetryOptions()), new TestClock(Now));

    [Fact]
    public async Task Rollup_ComputesMinMaxAvgCount_PerHour()
    {
        using var db = new Db();
        var h = new DateTime(2026, 1, 10, 11, 0, 0, DateTimeKind.Utc);
        await Seed(db, 1, "temperature", h.AddMinutes(5), -20);
        await Seed(db, 1, "temperature", h.AddMinutes(25), -16);
        await Seed(db, 1, "temperature", h.AddMinutes(45), -18);
        await Seed(db, 1, "temperature", h.AddHours(1).AddMinutes(1), -10);
        await M(db).RollupAsync();
        var rows = db.Fresh().Set<TelemetryHourly>().OrderBy(x => x.Hour).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal((-20d, -16d, -18d, 3), (rows[0].Min, rows[0].Max, rows[0].Avg, rows[0].Count));
        Assert.Equal(1, rows[1].Count);
    }

    [Fact]
    public async Task Rollup_IsIdempotent_AndUpsertsWhenNewDataArrives()
    {
        using var db = new Db();
        var h = new DateTime(2026, 1, 10, 11, 0, 0, DateTimeKind.Utc);
        await Seed(db, 1, "temperature", h.AddMinutes(5), -20);
        await M(db).RollupAsync();
        await M(db).RollupAsync();
        Assert.Equal(1, db.Fresh().Set<TelemetryHourly>().Count());

        await Seed(db, 1, "temperature", h.AddMinutes(10), -10);
        await M(db).RollupAsync();
        var row = db.Fresh().Set<TelemetryHourly>().Single();
        Assert.Equal(2, row.Count);
        Assert.Equal(-15d, row.Avg);
    }

    [Fact]
    public async Task Purge_DeletesOldRawRows_InBatches_KeepsRecent()
    {
        using var db = new Db();
        for (var i = 0; i < 5; i++)
            await Seed(db, 1, "temperature", Now.UtcDateTime.AddDays(-40).AddMinutes(i), -18);
        await Seed(db, 1, "temperature", Now.UtcDateTime.AddDays(-1), -18);
        var deleted = await M(db, new TelemetryOptions { RawRetentionDays = 30, DeleteBatchSize = 2 }).PurgeAsync();
        Assert.Equal(5, deleted);
        Assert.Equal(1, db.Fresh().Set<TelemetryReading>().Count());
    }

    [Fact]
    public async Task Purge_DoesNotTouchHourlyRollups()
    {
        using var db = new Db();
        db.Ctx.Add(new TelemetryHourly { EquipmentId = 1, Metric = "temperature", Hour = Now.UtcDateTime.AddDays(-90), Min = 1, Max = 2, Avg = 1.5, Count = 3 });
        await db.Ctx.SaveChangesAsync();
        await M(db).PurgeAsync();
        Assert.Equal(1, db.Fresh().Set<TelemetryHourly>().Count());
    }
}

public class TelemetryQueryTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(24, 24)]
    [InlineData(100000, 720)]
    public void Hours_AreClamped(int input, int expected) => Assert.Equal(expected, TelemetryLimits.Hours(input));

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(100, 100)]
    [InlineData(1_000_000, 5000)]
    public void Limit_IsClamped(int input, int expected) => Assert.Equal(expected, TelemetryLimits.Limit(input));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(9999, 365)]
    public void Days_AreClamped(int input, int expected) => Assert.Equal(expected, TelemetryLimits.Days(input));

    private static async Task Seed(Db db, int eq, string metric, DateTimeOffset ts, double v)
    {
        db.Ctx.Add(new TelemetryReading { EquipmentId = eq, Metric = metric, Ts = ts.UtcDateTime, Value = v, Unit = "u" });
        await db.Ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task Readings_RespectLimit_WindowAndMetric_NewestFirst()
    {
        using var db = new Db();
        for (var i = 0; i < 10; i++) await Seed(db, 1, "temperature", Now.AddMinutes(-i * 10), -18 + i);
        await Seed(db, 1, "energy", Now.AddMinutes(-1), 0.3);
        await Seed(db, 1, "temperature", Now.AddHours(-30), 99); // outside 24h
        var q = new TelemetryQueryService(db.Ctx, new TestClock(Now));
        var rows = await q.GetReadingsAsync(1, ["temperature"], 24, 3);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal("temperature", r.Metric));
        Assert.True(rows[0].Ts > rows[1].Ts);
    }

    [Fact]
    public async Task DailySummaries_AggregateHourlyRollups_WeightedByCount()
    {
        using var db = new Db();
        var day = new DateTime(2026, 1, 9, 0, 0, 0, DateTimeKind.Utc);
        db.Ctx.AddRange(
            new TelemetryHourly { EquipmentId = 1, Metric = "temperature", Hour = day.AddHours(1), Min = -20, Max = -16, Avg = -18, Count = 3 },
            new TelemetryHourly { EquipmentId = 1, Metric = "temperature", Hour = day.AddHours(2), Min = -19, Max = -10, Avg = -14, Count = 1 });
        await db.Ctx.SaveChangesAsync();
        var q = new TelemetryQueryService(db.Ctx, new TestClock(Now));
        var days = await q.GetDailyTemperatureSummariesAsync(1, 7);
        var d = Assert.Single(days);
        Assert.Equal(new DateOnly(2026, 1, 9), d.Date);
        Assert.Equal(-17d, d.Avg);
        Assert.Equal(-20d, d.Min);
        Assert.Equal(-10d, d.Max);
    }

    [Fact]
    public async Task Overview_ComputesLatest_TimeInRange_Count_LastSeen()
    {
        using var db = new Db();
        // 4 readings in 24h: 3 inside [-20,-16], 1 outside; newest is inside
        await Seed(db, 1, "temperature", Now.AddHours(-3), -10);
        await Seed(db, 1, "temperature", Now.AddHours(-2), -18);
        await Seed(db, 1, "temperature", Now.AddHours(-1), -19);
        await Seed(db, 1, "temperature", Now.AddMinutes(-5), -17);
        await Seed(db, 1, "energy", Now.AddMinutes(-4), 0.5);
        var q = new TelemetryQueryService(db.Ctx, new TestClock(Now));
        var ov = await q.GetOverviewAsync([(1, (-20m, -16m))]);
        var e = Assert.Single(ov);
        Assert.Equal(-17d, e.LastTemperature);
        Assert.Equal(75d, e.TimeInRangePct);
        Assert.Equal(5, e.ReadingsCount);
        Assert.Equal(0.5, e.LastEnergy);
        Assert.Equal(Now.AddMinutes(-4).UtcDateTime, e.LastSeen);
        Assert.Equal("normal", e.Status);
    }

    [Fact]
    public async Task Overview_NoData_ReportsUnknown()
    {
        using var db = new Db();
        var q = new TelemetryQueryService(db.Ctx, new TestClock(Now));
        var e = Assert.Single(await q.GetOverviewAsync([(7, (-20m, -16m))]));
        Assert.Null(e.LastTemperature);
        Assert.Null(e.TimeInRangePct);
        Assert.Equal(0, e.ReadingsCount);
        Assert.Equal("unknown", e.Status);
    }
}

public class TelemetryControllerTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class Facades(Func<int, int, bool> owned) : IEquipmentContextFacade, IProfilesContextFacade
    {
        public int OwnedCalls;
        public Task<bool> IsEquipmentOwnedBy(int equipmentId, int ownerId) { OwnedCalls++; return Task.FromResult(owned(equipmentId, ownerId)); }
        public Task<int> FetchOwnerIdByUserId(int userId) => Task.FromResult(userId == 10 ? 100 : 0);
        public Task<int> FetchProviderIdByUserId(int userId) => Task.FromResult(0);
        public Task<bool> EquipmentExists(int equipmentId) => Task.FromResult(true);
        public Task<EquipmentDto?> GetEquipmentByIdAsync(int equipmentId) => throw new NotImplementedException();
        public Task<IEnumerable<int>> FetchEquipmentIdsByOwnerId(int ownerId) => Task.FromResult<IEnumerable<int>>([1]);
        public Task<(decimal minTemp, decimal maxTemp)?> GetEquipmentOptimalTemperatureRange(int equipmentId) =>
            Task.FromResult<(decimal, decimal)?>((-20m, -16m));
        public Task<(DateTimeOffset installationDate, decimal minTemp, decimal maxTemp)?> GetEquipmentMaintenanceData(int equipmentId) => throw new NotImplementedException();
        public Task<int> GetTotalUsersCountAsync() => throw new NotImplementedException();
        public Task<int> GetTotalOwnersCountAsync() => throw new NotImplementedException();
        public Task<int> GetTotalProvidersCountAsync() => throw new NotImplementedException();
        public Task<int> GetTotalTechniciansCountAsync() => throw new NotImplementedException();
        public Task<OwnerDto?> GetOwnerByIdAsync(int ownerId) => throw new NotImplementedException();
        public Task<RenterProviderDto?> GetProviderByIdAsync(int providerId) => throw new NotImplementedException();
    }

    private static (TelemetryController c, Facades f, Db db) Build(User? caller, Func<int, int, bool>? owned = null)
    {
        var db = new Db();
        var facades = new Facades(owned ?? ((eq, owner) => eq == 1 && owner == 100));
        var cache = new MemoryCache(new MemoryCacheOptions());
        var access = new TelemetryAccess(facades, facades, cache);
        var ingest = new TelemetryIngestionService(db.Ctx, Options.Create(new TelemetryOptions()), new TestClock(Now));
        var c = new TelemetryController(ingest, access, Options.Create(new TelemetryOptions()), new FakeObservedPublisher())
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        if (caller != null) c.HttpContext.Items["User"] = caller;
        return (c, facades, db);
    }

    private static User Svc() => new() { Id = 1, Role = Roles.Service };
    private static User Owner() => new() { Id = 10, Role = Roles.Owner };
    private static User Stranger() => new() { Id = 11, Role = Roles.Owner };

    private static ReadingInput Reading(int eq = 1, double v = -18) =>
        new(eq, "temperature", v, "celsius", Now.AddMinutes(-1), null);

    [Fact]
    public async Task Single_AsService_Returns202WithCounts()
    {
        var (c, _, db) = Build(Svc());
        using var _ = db;
        var result = await c.IngestOne(1, Reading());
        var accepted = Assert.IsType<ObjectResult>(result);
        Assert.Equal(202, accepted.StatusCode);
        var body = Assert.IsType<IngestResult>(accepted.Value);
        Assert.Equal(1, body.Accepted);
    }

    [Fact]
    public async Task Single_InvalidReading_Returns400ProblemDetails()
    {
        var (c, _, db) = Build(Svc());
        using var _ = db;
        var result = await c.IngestOne(1, Reading(v: 9999));
        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(400, obj.StatusCode);
        Assert.IsAssignableFrom<ProblemDetails>(obj.Value);
    }

    [Fact]
    public async Task Single_BodyEquipmentMismatch_Returns400()
    {
        var (c, _, db) = Build(Svc());
        using var _ = db;
        var obj = Assert.IsType<ObjectResult>(await c.IngestOne(1, Reading(eq: 2)));
        Assert.Equal(400, obj.StatusCode);
    }

    [Fact]
    public async Task Owner_OfEquipment_Allowed_AndOwnershipIsCached()
    {
        var (c, f, db) = Build(Owner());
        using var _ = db;
        Assert.Equal(202, Assert.IsType<ObjectResult>(await c.IngestOne(1, Reading())).StatusCode);
        Assert.Equal(202, Assert.IsType<ObjectResult>(await c.IngestOne(1, Reading() with { Timestamp = Now.AddMinutes(-2) })).StatusCode);
        Assert.Equal(1, f.OwnedCalls);
    }

    [Fact]
    public async Task NonOwner_Gets403()
    {
        var (c, _, db) = Build(Stranger());
        using var _ = db;
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.IngestOne(1, Reading())).StatusCode);
    }

    [Fact]
    public async Task Owner_Of_OneEquipment_CannotBatchForAnother()
    {
        var (c, _, db) = Build(Owner());
        using var _ = db;
        var result = await c.IngestBatch([Reading(1), Reading(2)]);
        Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal(0, db.Fresh().Set<TelemetryReading>().Count());
    }

    [Fact]
    public async Task NoCaller_Gets401()
    {
        var (c, _, db) = Build(null);
        using var _ = db;
        Assert.Equal(401, Assert.IsType<ObjectResult>(await c.IngestOne(1, Reading())).StatusCode);
    }

    [Fact]
    public async Task Batch_Empty_Or_TooLarge_Returns400()
    {
        var (c, _, db) = Build(Svc());
        using var _ = db;
        Assert.Equal(400, Assert.IsType<ObjectResult>(await c.IngestBatch([])).StatusCode);
        var big = Enumerable.Range(0, 1001).Select(i => Reading() with { Timestamp = Now.AddSeconds(-i) }).ToList();
        Assert.Equal(400, Assert.IsType<ObjectResult>(await c.IngestBatch(big)).StatusCode);
    }

    [Fact]
    public async Task Batch_1000_IsAccepted()
    {
        var (c, _, db) = Build(Svc());
        using var _ = db;
        var items = Enumerable.Range(0, 1000).Select(i => Reading() with { Timestamp = Now.AddSeconds(-i - 1) }).ToList();
        var obj = Assert.IsType<ObjectResult>(await c.IngestBatch(items));
        Assert.Equal(202, obj.StatusCode);
        Assert.Equal(1000, ((IngestResult)obj.Value!).Accepted);
    }

    [Fact]
    public async Task Batch_AllInvalid_Returns400()
    {
        var (c, _, db) = Build(Svc());
        using var _ = db;
        Assert.Equal(400, Assert.IsType<ObjectResult>(await c.IngestBatch([Reading(v: 9999)])).StatusCode);
    }

    [Fact]
    public void Routes_Declared()
    {
        var single = typeof(TelemetryController).GetMethod(nameof(TelemetryController.IngestOne))!
            .GetCustomAttributes(typeof(HttpPostAttribute), false).Cast<HttpPostAttribute>().Single();
        Assert.Equal("~/api/v1/analytics/equipments/{equipmentId:int}/readings", single.Template);
        var batch = typeof(TelemetryController).GetMethod(nameof(TelemetryController.IngestBatch))!
            .GetCustomAttributes(typeof(HttpPostAttribute), false).Cast<HttpPostAttribute>().Single();
        Assert.Equal("~/api/v1/analytics/readings:batch", batch.Template);
    }
}

public class TelemetryConsumerTests
{
    [Fact]
    public async Task Consumer_IngestsEvent_AndRedeliveryIsDeduped()
    {
        var now = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
        using var db = new Db();
        var svc = new TelemetryIngestionService(db.Ctx, Options.Create(new TelemetryOptions()), new TestClock(now));
        var evt = new OsitoPolar.Shared.Events.Events.EquipmentReadingsRecorded
        {
            EquipmentId = 5,
            Readings = [new() { Metric = "temperature", Value = -18, Unit = "celsius", Timestamp = now.UtcDateTime.AddMinutes(-1) }]
        };
        var first = await EquipmentReadingsRecordedConsumer.HandleAsync(svc, evt);
        var second = await EquipmentReadingsRecordedConsumer.HandleAsync(svc, evt);
        Assert.Equal(1, first.Accepted);
        Assert.Equal(1, second.Duplicates);
        Assert.Equal(1, db.Fresh().Set<TelemetryReading>().Count());
    }
}

public class FacadeContractTests
{
    [Fact]
    public void EquipmentFacade_DoesNotCallNonExistentStatsEndpoints()
    {
        var names = typeof(IEquipmentContextFacade).GetMethods().Select(m => m.Name).ToList();
        Assert.DoesNotContain("GetEquipmentStatsAsync", names);
        Assert.DoesNotContain("GetTotalEquipmentCountAsync", names);
        Assert.DoesNotContain("GetAllEquipmentIdsAsync", names);
    }
}

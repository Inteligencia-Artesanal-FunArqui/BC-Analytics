using Microsoft.EntityFrameworkCore;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using Xunit;

namespace Analytics.Tests;

/// <summary>Guards the EF migrations: the model must match the snapshot, and a baseline migration must exist.</summary>
public class MigrationsInSyncTests
{
    private static AnalyticsDbContext Ctx() => new AnalyticsDbContextFactory().CreateDbContext([]);

    [Fact]
    public void Model_has_no_pending_changes_against_the_migrations_snapshot()
    {
        using var db = Ctx();
        Assert.False(db.Database.HasPendingModelChanges(),
            "Model changed without a migration: run 'dotnet ef migrations add <Name>' in the API project.");
    }

    [Fact]
    public void A_baseline_migration_exists()
    {
        using var db = Ctx();
        Assert.NotEmpty(db.Database.GetMigrations());
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;

/// <summary>Used only by "dotnet ef" (no DB connection is made to scaffold migrations).</summary>
public class AnalyticsDbContextFactory : IDesignTimeDbContextFactory<AnalyticsDbContext>
{
    public AnalyticsDbContext CreateDbContext(string[] args)
    {
        var conn = Environment.GetEnvironmentVariable("DESIGN_TIME_CONNECTION")
                   ?? "Server=localhost;Database=design;User=design;Password=design";
        var b = new DbContextOptionsBuilder<AnalyticsDbContext>();
        b.UseMySql(conn, new MySqlServerVersion(new Version(8, 0, 40)));
        return new AnalyticsDbContext(b.Options);
    }
}

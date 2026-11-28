using OsitoPolar.Shared.Caching;
using OsitoPolar.Shared.Resilience;
using OsitoPolar.Shared.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;
using Pomelo.EntityFrameworkCore.MySql.Infrastructure;
using OsitoPolar.Analytics.Service.Domain.Repositories;
using OsitoPolar.Analytics.Service.Domain.Services;
using OsitoPolar.Analytics.Service.Application.Internal.CommandServices;
using OsitoPolar.Analytics.Service.Application.Internal.QueryServices;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Analytics.Service.Infrastructure.Persistence.EFC.Repositories;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Persistence.EFC.Configuration.Extensions;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Interfaces.ASP.Configuration;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Interfaces.ASP.Configuration.Extensions;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Configuration;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware.Extensions;
using MassTransit;
using OsitoPolar.Analytics.Service.Telemetry.Application;
using OsitoPolar.Analytics.Service.Ml;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

// CORS Configuration
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAllPolicy",
        policy => policy.AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader()
            .WithExposedHeaders("Retry-After"));
});

// Database Configuration
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings__DefaultConnection is not configured (set it via environment).");

builder.Services.AddDbContext<AnalyticsDbContext>(options =>
{
    if (connectionString != null)
    {
        options.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString))
            .EnableSensitiveDataLogging()
            .EnableDetailedErrors();
    }
});

// ⚠️ CRÍTICO: Register DbContext as base class for UnitOfWork and BaseRepository
// Sin esto, obtendrás error: "Unable to resolve service for type 'Microsoft.EntityFrameworkCore.DbContext'"
builder.Services.AddScoped<DbContext>(provider => provider.GetRequiredService<AnalyticsDbContext>());

// JWT Token Configuration - Must use same secret as IAM Service
builder.Services.Configure<TokenSettings>(builder.Configuration.GetSection("TokenSettings"));
if (string.IsNullOrWhiteSpace(builder.Configuration["TokenSettings:Secret"]))
    throw new InvalidOperationException("TokenSettings__Secret is not configured (set it via environment).");
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddTransient<ServiceTokenHandler>();

// Dependency Injection - Repositories
builder.Services.AddScoped<IAnalyticsRepository, AnalyticsRepository>();

// Dependency Injection - Unit of Work
builder.Services.AddScoped<OsitoPolar.Analytics.Service.Shared.Domain.Repositories.IUnitOfWork, OsitoPolar.Analytics.Service.Shared.Infrastructure.Persistence.EFC.Repositories.UnitOfWork>();

// Telemetry (time-series ingestion, rollups, retention)
builder.Services.Configure<TelemetryOptions>(builder.Configuration.GetSection("Telemetry"));
builder.Services.AddMemoryCache();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<TelemetryIngestionService>();
builder.Services.AddScoped<TelemetryQueryService>();
builder.Services.AddScoped<TelemetrySeriesSource>();
builder.Services.AddScoped<ITemperatureObservedPublisher, MassTransitTemperatureObservedPublisher>();
builder.Services.AddScoped<TelemetryMaintenance>();
builder.Services.AddScoped<TelemetryAccess>();
builder.Services.AddHostedService<TelemetryMaintenanceService>();

// ML: forecasting, anomaly detection, maintenance risk (models trained off the request path)
builder.Services.AddMlAnalytics(builder.Configuration);

// Dependency Injection - Services
builder.Services.AddScoped<IAnalyticsCommandService, AnalyticsCommandService>();
builder.Services.AddScoped<IAnalyticsQueryService, AnalyticsQueryService>();

// ✅ PHASE 2: HTTP Facades for Microservices Communication
// Analytics Service needs READ-ONLY access to other services for gathering metrics
builder.Services.AddHttpClient<OsitoPolar.Analytics.Service.Shared.Interfaces.ACL.IProfilesContextFacade,
    OsitoPolar.Analytics.Service.Application.ACL.Services.ProfilesHttpFacade>(client =>
{
    var profilesUrl = builder.Configuration["ServiceUrls:ProfilesService"]
        ?? throw new InvalidOperationException("ProfilesService URL not configured");
    client.BaseAddress = new Uri(profilesUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.Add("User-Agent", "Analytics-Service/1.0");
}).AddOsitoResilience().AddHttpMessageHandler<ServiceTokenHandler>();

builder.Services.AddHttpClient<OsitoPolar.Analytics.Service.Shared.Interfaces.ACL.IEquipmentContextFacade,
    OsitoPolar.Analytics.Service.Application.ACL.Services.EquipmentHttpFacade>(client =>
{
    var equipmentUrl = builder.Configuration["ServiceUrls:EquipmentService"]
        ?? throw new InvalidOperationException("EquipmentService URL not configured");
    client.BaseAddress = new Uri(equipmentUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.Add("User-Agent", "Analytics-Service/1.0");
}).AddOsitoResilience().AddHttpMessageHandler<ServiceTokenHandler>();

// ===========================
// MassTransit + RabbitMQ Configuration
// ===========================
builder.Services.AddMassTransit(x =>
{
    // One queue per service+consumer ("analytics-<Message>"): the default name is the consumer class name, so two services with a same-named consumer would compete for one queue and split the messages.
    x.SetEndpointNameFormatter(new DefaultEndpointNameFormatter("analytics-", includeNamespace: false));

    x.AddConsumer<EquipmentReadingsRecordedConsumer>();

    // Configure RabbitMQ
    x.UsingRabbitMq((context, cfg) =>
    {
        var rabbitMqHost = builder.Configuration["RabbitMQ:Host"] ?? "localhost";
        var rabbitMqPort = builder.Configuration["RabbitMQ:Port"] ?? "5672";
        var rabbitMqUser = builder.Configuration["RabbitMQ:Username"] ?? "guest";
        var rabbitMqPass = builder.Configuration["RabbitMQ:Password"] is { Length: > 0 } rmqPass ? rmqPass : "guest";

        cfg.Host($"rabbitmq://{rabbitMqHost}:{rabbitMqPort}", h =>
        {
            h.Username(rabbitMqUser);
            h.Password(rabbitMqPass);
        });

        // Configure message retry policy
        cfg.UseMessageRetry(r => r.Incremental(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)));

        // Auto-configure all consumers
        cfg.ConfigureEndpoints(context);
    });
});

Console.WriteLine("✅ MassTransit + RabbitMQ configured for Analytics Service");

// Controllers
builder.Services.AddControllers(options =>
{
    options.Conventions.Add(new KebabCaseRouteNamingConvention());
});
OsitoPolar.Analytics.Service.Shared.Contracts.ApiContractExtensions.AddApiContract(builder.Services);

// Swagger/OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "OsitoPolar Analytics Service API",
        Version = "v1",
        Description = "Analytics Microservice - Equipment Analytics & Monitoring"
    });
    options.EnableAnnotations();
});

builder.Services.AddOsitoHealth().AddDbContextReadyCheck<AnalyticsDbContext>();

builder.Services.AddLookupCache();

var app = builder.Build();

// Verify database connection on startup
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var context = services.GetRequiredService<AnalyticsDbContext>();
    try
    {
        if (builder.Configuration.GetValue<bool>("Database:UseMigrations")) context.Database.Migrate(); // baseline first, see SCHEMA-CHANGES.md
        else
        {
            context.Database.EnsureCreated();
            // Databases created by an older model never get new tables/columns from EnsureCreated: add them (additive, idempotent, never throws).
            if (builder.Configuration.GetValue("Database:AutoUpgrade", true))
                OsitoPolar.Shared.Schema.SchemaUpgrader.UpgradeAsync(context, scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("SchemaUpgrader")).GetAwaiter().GetResult();
        }
        Console.WriteLine("✅ Database connection successful and schema ensured");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"❌ Database connection failed: {ex.Message}");
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

OsitoPolar.Analytics.Service.Shared.Contracts.ApiContractExtensions.UseApiExceptionHandler(app);
app.UseCors("AllowAllPolicy");

// JWT Authorization Middleware - validates tokens and sets HttpContext.Items["User"]
app.UseRequestAuthorization();

app.UseAuthorization();

app.MapControllers();
app.MapOsitoHealth();

Console.WriteLine("🚀 Analytics Service running on port 5008");

app.Run();

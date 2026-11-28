using OsitoPolar.Analytics.Service.Ml.Application;
using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Infrastructure;
using OsitoPolar.Analytics.Service.Ml.Interfaces;

namespace OsitoPolar.Analytics.Service.Ml;

public static class MlServiceCollectionExtensions
{
    /// <summary>Ports -> ML.NET adapters, persistence-backed services and the training job. Models are trained off the request path.</summary>
    public static IServiceCollection AddMlAnalytics(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MlOptions>(configuration.GetSection("ML"));
        services.AddSingleton<ITemperatureForecaster, MlNetSsaForecaster>();
        services.AddSingleton<IAnomalyDetector, MlNetAnomalyDetector>();
        services.AddSingleton<RuleBasedMaintenanceRiskModel>();
        services.AddScoped<MlDataSource>();
        services.AddScoped<ModelStore>();
        services.AddScoped<ForecastService>();
        services.AddScoped<AnomalyScanner>();
        services.AddScoped<RiskService>();
        services.AddScoped<ModelTrainingService>();
        services.AddScoped<EquipmentReadAccess>();
        services.AddSingleton<TrainingCoordinator>();
        services.AddHostedService<ModelTrainingHostedService>();
        return services;
    }
}

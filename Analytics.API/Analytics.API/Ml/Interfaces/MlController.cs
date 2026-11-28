using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using OsitoPolar.Analytics.Service.Infrastructure.Pipeline.Middleware.Attributes;
using OsitoPolar.Analytics.Service.Ml.Application;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;

namespace OsitoPolar.Analytics.Service.Ml.Interfaces;

/// <summary>Who may read an equipment's analytics: admin/service, or the owner/provider that owns it.</summary>
public class EquipmentReadAccess(IEquipmentContextFacade equipment, IProfilesContextFacade profiles)
{
    /// <summary>Null when allowed; otherwise the error result.</summary>
    public async Task<IActionResult?> DenyAsync(User? caller, int equipmentId)
    {
        if (caller == null) return Problem(401, "Unauthorized");
        if (caller.Role is Roles.Admin or Roles.Service) return null;

        var profileId = await profiles.FetchOwnerIdByUserId(caller.Id);
        if (profileId == 0) profileId = await profiles.FetchProviderIdByUserId(caller.Id);
        if (profileId == 0) return Problem(403, "Forbidden", "Only owners or providers can view analytics.");
        if (!await equipment.EquipmentExists(equipmentId)) return Problem(404, "Equipment not found");
        if (!await equipment.IsEquipmentOwnedBy(equipmentId, profileId))
            return Problem(403, "Forbidden", "You do not have permission to view this equipment's analytics.");
        return null;
    }

    private static ObjectResult Problem(int status, string title, string? detail = null) =>
        new(new ProblemDetails { Status = status, Title = title, Detail = detail }) { StatusCode = status };
}

/// <summary>Real-ML endpoints: forecast with confidence band, persisted anomaly events, maintenance risk, model admin.</summary>
[Authorize]
[ApiController]
[Produces(MediaTypeNames.Application.Json)]
public class MlController(EquipmentReadAccess access, ForecastService forecasts, AnomalyScanner anomalies, RiskService risk,
    ModelStore models, TrainingCoordinator trainer) : ControllerBase
{
    [HttpGet("~/api/v1/analytics/equipments/{equipmentId:int}/forecast")]
    public async Task<IActionResult> Forecast(int equipmentId, [FromQuery] int horizonHours = 24, [FromQuery] double confidence = 0.9)
    {
        if (await access.DenyAsync(HttpContext.GetCaller(), equipmentId) is { } denied) return denied;
        return Ok(await forecasts.GetAsync(equipmentId, horizonHours, confidence, HttpContext.RequestAborted));
    }

    [HttpGet("~/api/v1/analytics/equipments/{equipmentId:int}/anomalies")]
    public async Task<IActionResult> Anomalies(int equipmentId, [FromQuery] int days = 7)
    {
        if (await access.DenyAsync(HttpContext.GetCaller(), equipmentId) is { } denied) return denied;
        return Ok(await anomalies.GetAsync(equipmentId, days, HttpContext.RequestAborted));
    }

    [HttpGet("~/api/v1/analytics/equipments/{equipmentId:int}/maintenance-forecast")]
    public async Task<IActionResult> MaintenanceForecast(int equipmentId)
    {
        if (await access.DenyAsync(HttpContext.GetCaller(), equipmentId) is { } denied) return denied;
        return Ok(await risk.GetAsync(equipmentId, HttpContext.RequestAborted));
    }

    [RequireRoles(Roles.Admin, Roles.Service)]
    [HttpGet("~/api/v1/analytics/models")]
    public async Task<IActionResult> Models()
    {
        var items = await models.OverviewAsync(HttpContext.RequestAborted);
        return Ok(new { items, lastRun = trainer.Last });
    }

    /// <summary>Starts a retrain in the background. While one runs, returns 202 with the same run id.</summary>
    [RequireRoles(Roles.Admin, Roles.Service)]
    [HttpPost("~/api/v1/analytics/models/retrain")]
    public IActionResult Retrain()
    {
        var (run, started) = trainer.Trigger("manual");
        return Accepted(new { runId = run.Id, status = run.Status, alreadyRunning = !started, startedAt = run.StartedAt });
    }
}

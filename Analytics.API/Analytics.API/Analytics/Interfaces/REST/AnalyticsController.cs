using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;
using OsitoPolar.Analytics.Service.Domain.Model.Queries;
using OsitoPolar.Analytics.Service.Domain.Services;
using OsitoPolar.Analytics.Service.Interfaces.REST.Resources;
using OsitoPolar.Analytics.Service.Interfaces.REST.Transform;
using OsitoPolar.Analytics.Service.Domain.Model.Aggregates;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;
using User = OsitoPolar.Analytics.Service.Shared.Domain.Model.User;
using OsitoPolar.Analytics.Service.Infrastructure.Pipeline.Middleware.Attributes;
using OsitoPolar.Analytics.Service.Telemetry.Application;
using OsitoPolar.Analytics.Service.Telemetry.Domain;

namespace OsitoPolar.Analytics.Service.Interfaces.REST;

/// <summary>
/// RESTful API Controller for Equipment Analytics
/// Analytics = Queries only, Commands moved to Equipment Management
/// </summary>
[Authorize]
[ApiController]
[Route("api/v1/analytics/equipments")]  // Plural route for consistency
[Produces(MediaTypeNames.Application.Json)]
[SwaggerTag("Available Analytics Endpoints")]
public class AnalyticsController : ControllerBase
{
    private const int MaxOverviewEquipments = 200;

    private readonly TelemetryQueryService _telemetry;
    private readonly IProfilesContextFacade _profilesFacade;
    private readonly IEquipmentContextFacade _equipmentFacade;

    public AnalyticsController(
        TelemetryQueryService telemetry,
        IProfilesContextFacade profilesFacade,
        IEquipmentContextFacade equipmentFacade)
    {
        _telemetry = telemetry;
        _profilesFacade = profilesFacade;
        _equipmentFacade = equipmentFacade;
    }

    /// <summary>
    /// Helper method to get the authenticated profile ID (Owner or Provider)
    /// </summary>
    /// <returns>The profile ID or error result</returns>
    private async Task<(ActionResult? error, int profileId)> GetAuthenticatedProfileId()
    {
        var user = (User?)HttpContext.Items["User"];
        if (user == null)
            return (Unauthorized(new { message = "User not authenticated" }), 0);

        // Try to get Owner ID first
        var ownerId = await _profilesFacade.FetchOwnerIdByUserId(user.Id);
        if (ownerId > 0)
            return (null, ownerId);

        // If not an Owner, try Provider
        var providerId = await _profilesFacade.FetchProviderIdByUserId(user.Id);
        if (providerId > 0)
            return (null, providerId);

        return (StatusCode(StatusCodes.Status403Forbidden,
            new { message = "User profile not found. Only owners or providers can view analytics." }), 0);
    }

    /// <summary>
    /// Get equipment readings (temperature, energy, all)
    /// Unified endpoint that replaces separate temperature-readings and energy-readings
    /// </summary>
    /// <param name="equipmentId">Equipment identifier</param>
    /// <param name="type">Type of readings: temperature, energy, all</param>
    /// <param name="hours">Hours to look back (default 24)</param>
    /// <param name="limit">Maximum number of readings (default 100)</param>
    /// <returns>Unified list of readings</returns>
    [HttpGet("{equipmentId:int}/readings")]
    [SwaggerOperation(
        Summary = "Get Equipment Readings",
        Description = "Retrieves equipment readings (temperature, energy) with flexible filtering. Only returns data for equipment owned by the authenticated user.",
        OperationId = "GetEquipmentReadings")]
    [SwaggerResponse(StatusCodes.Status200OK, "Readings retrieved successfully", typeof(UnifiedReadingResponse))]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Equipment not found")]
    [SwaggerResponse(StatusCodes.Status403Forbidden, "Equipment does not belong to the authenticated owner")]
    public async Task<ActionResult<UnifiedReadingResponse>> GetEquipmentReadings(
        int equipmentId,
        [FromQuery] string type = "all",        // temperature, energy, all
        [FromQuery] int hours = 24,
        [FromQuery] int limit = 100)
    {
        // Get authenticated owner ID
        var (error, profileId) = await GetAuthenticatedProfileId();
        if (error != null) return error;

        // Verify equipment ownership using Facade
        var equipmentExists = await _equipmentFacade.EquipmentExists(equipmentId);
        if (!equipmentExists)
            return NotFound(new { message = "Equipment not found" });

        var isOwnedByUser = await _equipmentFacade.IsEquipmentOwnedBy(equipmentId, profileId);
        if (!isOwnedByUser)
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = "You don't have permission to view analytics for this equipment" });

        try
        {
            var metrics = type switch
            {
                "all" => TelemetryMetrics.All,
                "temperature" or "energy" or "door_open" or "defrost" => [type],
                _ => null
            };
            if (metrics is null)
                return BadRequest(new ProblemDetails { Status = 400, Title = "Invalid type", Detail = "type must be temperature, energy, door_open, defrost or all." });

            hours = TelemetryLimits.Hours(hours);
            limit = TelemetryLimits.Limit(limit);
            var rows = await _telemetry.GetReadingsAsync(equipmentId, metrics, hours, limit);

            var response = new UnifiedReadingResponse
            {
                Data = rows.Select(r => new UnifiedReadingResource
                {
                    Id = r.Id,
                    EquipmentId = r.EquipmentId,
                    Type = r.Metric,
                    Value = (decimal)r.Value,
                    Unit = r.Unit,
                    Timestamp = new DateTimeOffset(DateTime.SpecifyKind(r.Ts, DateTimeKind.Utc)),
                    Status = r.Quality ?? "normal"
                }).ToList(),
                Total = rows.Count,
                EquipmentId = equipmentId,
                Type = type,
                Period = $"{hours}h"
            };

            return Ok(response);
        }
        catch (Exception ex)
        {
            HttpContext.RequestServices.GetService<ILogger<AnalyticsController>>()?.LogError(ex, "Request failed");
            return BadRequest(new { message = "The request could not be completed." });
        }
    }

    /// <summary>
    /// Get equipment analytics summaries (daily averages, trends, etc.)
    /// Unified endpoint that replaces daily-temperature-averages
    /// </summary>
    /// <param name="equipmentId">Equipment identifier</param>
    /// <param name="type">Summary type: daily-averages, weekly-trends</param>
    /// <param name="days">Days to look back (default 7)</param>
    /// <returns>Analytics summaries</returns>
    [HttpGet("{equipmentId:int}/summaries")]
    [SwaggerOperation(
        Summary = "Get Equipment Analytics Summaries",
        Description = "Retrieves processed analytics data like daily averages and trends. Only returns data for equipment owned by the authenticated user.",
        OperationId = "GetEquipmentSummaries")]
    [SwaggerResponse(StatusCodes.Status200OK, "Summaries retrieved successfully", typeof(AnalyticsSummaryResponse))]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Equipment not found")]
    [SwaggerResponse(StatusCodes.Status403Forbidden, "Equipment does not belong to the authenticated owner")]
    public async Task<ActionResult<AnalyticsSummaryResponse>> GetEquipmentSummaries(
        int equipmentId,
        [FromQuery] string type = "daily-averages",  // daily-averages, weekly-trends
        [FromQuery] int days = 7)
    {
        // Get authenticated owner ID
        var (error, profileId) = await GetAuthenticatedProfileId();
        if (error != null) return error;

        // Verify equipment ownership using Facade
        var equipmentExists = await _equipmentFacade.EquipmentExists(equipmentId);
        if (!equipmentExists)
            return NotFound(new { message = "Equipment not found" });

        var isOwnedByUser = await _equipmentFacade.IsEquipmentOwnedBy(equipmentId, profileId);
        if (!isOwnedByUser)
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = "You don't have permission to view analytics for this equipment" });

        try
        {
            days = TelemetryLimits.Days(days);
            var summaries = new List<AnalyticsSummaryResource>();

            if (type == "daily-averages")
            {
                var daily = await _telemetry.GetDailyTemperatureSummariesAsync(equipmentId, days);
                summaries.AddRange(daily.Select((d, i) => new AnalyticsSummaryResource
                {
                    Id = i + 1,
                    EquipmentId = equipmentId,
                    Date = d.Date.ToString("yyyy-MM-dd"),
                    Type = "daily-average",
                    AverageTemperature = Math.Round((decimal)d.Avg, 2),
                    MinTemperature = Math.Round((decimal)d.Min, 2),
                    MaxTemperature = Math.Round((decimal)d.Max, 2)
                }));
            }

            var response = new AnalyticsSummaryResponse
            {
                Data = summaries,
                Total = summaries.Count,
                EquipmentId = equipmentId,
                Type = type,
                Days = days
            };

            return Ok(response);
        }
        catch (Exception ex)
        {
            HttpContext.RequestServices.GetService<ILogger<AnalyticsController>>()?.LogError(ex, "Request failed");
            return BadRequest(new { message = "The request could not be completed." });
        }
    }

    /// <summary>
    /// Get analytics overview for multiple equipments
    /// New efficient endpoint for dashboard views
    /// </summary>
    /// <param name="ids">Comma-separated equipment IDs</param>
    /// <param name="type">Data type: current, summary</param>
    /// <returns>Multi-equipment analytics overview</returns>
    [HttpGet("overview")]
    [SwaggerOperation(
        Summary = "Get Multiple Equipments Analytics Overview",
        Description = "Retrieves analytics overview for multiple equipments owned by the authenticated user. Equipment IDs are optional - if not provided, returns overview for all owner's equipment.",
        OperationId = "GetEquipmentsAnalyticsOverview")]
    [SwaggerResponse(StatusCodes.Status200OK, "Overview retrieved successfully")]
    [SwaggerResponse(StatusCodes.Status403Forbidden, "Some equipment does not belong to the authenticated owner")]
    public async Task<ActionResult> GetEquipmentsAnalyticsOverview(
        [FromQuery] string ids = "",
        [FromQuery] string type = "current")
    {
        // Get authenticated owner ID
        var (error, profileId) = await GetAuthenticatedProfileId();
        if (error != null) return error;

        try
        {
            // Get user's equipment IDs (works for both owners and providers)
            var userEquipmentIds = (await _equipmentFacade.FetchEquipmentIdsByOwnerId(profileId)).ToHashSet();

            List<int> equipmentIds;
            if (string.IsNullOrWhiteSpace(ids))
            {
                equipmentIds = userEquipmentIds.ToList();
            }
            else
            {
                equipmentIds = new List<int>();
                foreach (var raw in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!int.TryParse(raw, out var parsed))
                        return BadRequest(new ProblemDetails { Status = 400, Title = "Invalid ids", Detail = $"'{raw}' is not a valid equipment id." });
                    equipmentIds.Add(parsed);
                }
                equipmentIds = equipmentIds.Distinct().ToList();

                var unauthorizedIds = equipmentIds.Where(id => !userEquipmentIds.Contains(id)).ToList();
                if (unauthorizedIds.Any())
                    return StatusCode(StatusCodes.Status403Forbidden,
                        new { message = $"You don't have permission to view analytics for equipment IDs: {string.Join(", ", unauthorizedIds)}" });
            }

            if (equipmentIds.Count > MaxOverviewEquipments)
                return BadRequest(new ProblemDetails { Status = 400, Title = "Too many equipments", Detail = $"At most {MaxOverviewEquipments} equipments per overview." });

            if (!equipmentIds.Any())
                return Ok(new { message = "No equipment found for this owner", equipments = new List<object>() });

            var items = new List<(int, (decimal, decimal)?)>();
            foreach (var id in equipmentIds)
                items.Add((id, await _equipmentFacade.GetEquipmentOptimalTemperatureRange(id)));

            var rows = await _telemetry.GetOverviewAsync(items.Select(i => (i.Item1, i.Item2 is { } r ? ((decimal, decimal)?)r : null)));
            var withRange = rows.Where(r => r.TimeInRangePct != null).ToList();

            var overview = new
            {
                equipments = rows.Select(r => new
                {
                    equipmentId = r.EquipmentId,
                    lastTemperature = r.LastTemperature,
                    lastEnergyReading = r.LastEnergy,
                    status = r.Status,
                    lastReadingTime = r.LastSeen is { } t ? (DateTimeOffset?)new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null,
                    lastSeen = r.LastSeen is { } t2 ? (DateTimeOffset?)new DateTimeOffset(DateTime.SpecifyKind(t2, DateTimeKind.Utc)) : null,
                    timeInRangePct = r.TimeInRangePct,
                    readingsCount = r.ReadingsCount
                }),
                summary = new
                {
                    totalEquipments = rows.Count,
                    normalCount = rows.Count(r => r.Status == "normal"),
                    warningCount = rows.Count(r => r.Status == "warning"),
                    criticalCount = rows.Count(r => r.Status == "critical"),
                    unknownCount = rows.Count(r => r.Status == "unknown"),
                    avgTimeInRangePct = withRange.Count > 0 ? Math.Round(withRange.Average(r => r.TimeInRangePct!.Value), 1) : (double?)null,
                    totalReadings = rows.Sum(r => r.ReadingsCount)
                }
            };

            return Ok(overview);
        }
        catch (Exception ex)
        {
            HttpContext.RequestServices.GetService<ILogger<AnalyticsController>>()?.LogError(ex, "Request failed");
            return BadRequest(new { message = "The request could not be completed." });
        }
    }
}
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;
using OsitoPolar.Analytics.Service.Domain.Model.Aggregates;
using OsitoPolar.Analytics.Service.Domain.Repositories;
using User = OsitoPolar.Analytics.Service.Shared.Domain.Model.User;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;
using OsitoPolar.Analytics.Service.Infrastructure.Pipeline.Middleware.Attributes;

namespace OsitoPolar.Analytics.Service.Interfaces.REST;

/// <summary>
/// Advanced Analytics Controller
/// Provides health scores and cost analysis (anomalies, forecast and maintenance-forecast are served by Ml.Interfaces.MlController)
/// </summary>
[Authorize]
[ApiController]
[Route("api/v1/analytics/equipments")]
[Produces(MediaTypeNames.Application.Json)]
[SwaggerTag("Advanced Analytics - Health, Anomalies, Costs, Maintenance")]
public class AdvancedAnalyticsController : ControllerBase
{
    private readonly IAnalyticsRepository _analyticsRepository;
    private readonly IEquipmentContextFacade _equipmentFacade;
    private readonly IProfilesContextFacade _profilesFacade;

    public AdvancedAnalyticsController(
        IAnalyticsRepository analyticsRepository,
        IEquipmentContextFacade equipmentFacade,
        IProfilesContextFacade profilesFacade)
    {
        _analyticsRepository = analyticsRepository;
        _equipmentFacade = equipmentFacade;
        _profilesFacade = profilesFacade;
    }

    /// <summary>
    /// Helper method to verify equipment ownership (supports both Owner and Provider)
    /// </summary>
    private async Task<(ActionResult? error, int profileId, string profileType)> VerifyOwnership(int equipmentId)
    {
        var user = (User?)HttpContext.Items["User"];
        if (user == null)
            return (Unauthorized(new { message = "User not authenticated" }), 0, "");

        // Try to get Owner ID first
        var ownerId = await _profilesFacade.FetchOwnerIdByUserId(user.Id);
        var providerId = 0;
        var profileType = "Owner";

        if (ownerId == 0)
        {
            // If not an Owner, try Provider
            providerId = await _profilesFacade.FetchProviderIdByUserId(user.Id);
            if (providerId == 0)
                return (StatusCode(StatusCodes.Status403Forbidden,
                    new { message = "User profile not found. Only owners or providers can view analytics." }), 0, "");
            profileType = "Provider";
        }

        var profileId = ownerId > 0 ? ownerId : providerId;

        var equipmentExists = await _equipmentFacade.EquipmentExists(equipmentId);
        if (!equipmentExists)
            return (NotFound(new { message = "Equipment not found" }), 0, "");

        var isOwnedByUser = await _equipmentFacade.IsEquipmentOwnedBy(equipmentId, profileId);
        if (!isOwnedByUser)
            return (StatusCode(StatusCodes.Status403Forbidden,
                new { message = "You don't have permission to view this equipment's analytics" }), 0, "");

        return (null, profileId, profileType);
    }

    /// <summary>
    /// Get equipment health metrics
    /// </summary>
    [HttpGet("{equipmentId:int}/health")]
    [SwaggerOperation(
        Summary = "Get Equipment Health Score",
        Description = "Analyzes temperature stability and returns health metrics including variance, trends, and overall score",
        OperationId = "GetEquipmentHealth")]
    [SwaggerResponse(StatusCodes.Status200OK, "Health metrics calculated")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Equipment not found")]
    [SwaggerResponse(StatusCodes.Status403Forbidden, "Access denied")]
    public async Task<IActionResult> GetEquipmentHealth(
        int equipmentId,
        [FromQuery] int days = 7)
    {
        var (error, _, _) = await VerifyOwnership(equipmentId);
        if (error != null) return error;

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
            var readings = await _analyticsRepository.FindTemperatureReadingsByDateRangeAsync(
                equipmentId,
                cutoff,
                DateTimeOffset.UtcNow
            );

            var readingsList = readings.ToList();
            var health = EquipmentAnalytics.CalculateHealth(readingsList);

            return Ok(health);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AdvancedAnalytics] Error calculating health: {ex.Message}");
            return BadRequest(new { message = "The request could not be completed." });
        }
    }

    /// <summary>
    /// Get cost analysis
    /// </summary>
    [HttpGet("{equipmentId:int}/costs")]
    [SwaggerOperation(
        Summary = "Get Energy Cost Analysis",
        Description = "Calculates energy costs, compares to previous period, and provides cost-saving recommendations",
        OperationId = "GetCostAnalysis")]
    [SwaggerResponse(StatusCodes.Status200OK, "Cost analysis complete")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Equipment not found")]
    [SwaggerResponse(StatusCodes.Status403Forbidden, "Access denied")]
    public async Task<IActionResult> GetCostAnalysis(
        int equipmentId,
        [FromQuery] int days = 30,
        [FromQuery] decimal rate = 0.12m)
    {
        var (error, _, _) = await VerifyOwnership(equipmentId);
        if (error != null) return error;

        try
        {
            // Current period
            var currentStart = DateTimeOffset.UtcNow.AddDays(-days);
            var currentReadings = await _analyticsRepository.FindEnergyReadingsByEquipmentIdAsync(
                equipmentId,
                days * 24
            );

            // Previous period
            var previousStart = currentStart.AddDays(-days);
            var previousReadings = (await _analyticsRepository.FindEnergyReadingsByEquipmentIdAsync(
                equipmentId,
                days * 24 * 2
            )).Where(r => r.Timestamp < currentStart);

            var costAnalysis = EquipmentAnalytics.CalculateCosts(
                currentReadings.ToList(),
                previousReadings.ToList(),
                rate
            );

            return Ok(costAnalysis);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AdvancedAnalytics] Error calculating costs: {ex.Message}");
            return BadRequest(new { message = "The request could not be completed." });
        }
    }
}

using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OsitoPolar.Analytics.Service.Infrastructure.Pipeline.Middleware.Attributes;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Pipeline.Middleware;
using OsitoPolar.Analytics.Service.Telemetry.Application;

namespace OsitoPolar.Analytics.Service.Telemetry.Interfaces;

/// <summary>Telemetry ingestion (devices, Equipment service, simulator). Analytics owns the time series.</summary>
[Authorize]
[ApiController]
[Produces(MediaTypeNames.Application.Json)]
public class TelemetryController(TelemetryIngestionService ingestion, TelemetryAccess access, IOptions<TelemetryOptions> options,
    ITemperatureObservedPublisher observed, ILogger<TelemetryController>? logger = null)
    : ControllerBase
{
    /// <summary>Ingest one reading. Replays are ignored (counted as duplicates).</summary>
    [HttpPost("~/api/v1/analytics/equipments/{equipmentId:int}/readings")]
    public async Task<IActionResult> IngestOne(int equipmentId, [FromBody] ReadingInput body)
    {
        if (HttpContext.GetCaller() is not { } caller) return Fail(401, "Unauthorized");
        if (body is null) return Fail(400, "Invalid reading", "A JSON body is required.");
        if (body.EquipmentId != 0 && body.EquipmentId != equipmentId)
            return Fail(400, "Invalid reading", "equipmentId in the body does not match the route.");

        var input = body with { EquipmentId = equipmentId };
        if (!await access.CanWriteAsync(caller, [equipmentId]))
            return Fail(403, "Forbidden", "You cannot write readings for this equipment.");

        var error = TelemetryValidator.Validate(input, DateTime.UtcNow, options.Value);
        if (error != null) return Fail(400, "Invalid reading", error);

        var result = await ingestion.IngestAsync([input], HttpContext.RequestAborted);
        await NotifyAsync(result);
        return new ObjectResult(result) { StatusCode = 202 };
    }

    /// <summary>Ingest up to 1000 readings (possibly several equipments) in one call.</summary>
    [HttpPost("~/api/v1/analytics/readings:batch")]
    public async Task<IActionResult> IngestBatch([FromBody] List<ReadingInput> body)
    {
        if (HttpContext.GetCaller() is not { } caller) return Fail(401, "Unauthorized");
        if (body is null || body.Count == 0) return Fail(400, "Invalid batch", "The batch must contain at least one reading.");
        if (body.Count > options.Value.MaxBatchSize)
            return Fail(400, "Invalid batch", $"A batch can hold at most {options.Value.MaxBatchSize} readings.");
        if (body.Any(r => r is null)) return Fail(400, "Invalid batch", "The batch contains null items.");

        if (!await access.CanWriteAsync(caller, body.Select(r => r.EquipmentId)))
            return Fail(403, "Forbidden", "You cannot write readings for one or more of these equipments.");

        var result = await ingestion.IngestAsync(body, HttpContext.RequestAborted);
        await NotifyAsync(result);
        if (result.Accepted == 0 && result.Duplicates == 0 && result.Rejected.Count > 0)
        {
            var problem = new ProblemDetails { Status = 400, Title = "Invalid batch", Detail = "Every reading in the batch was rejected." };
            problem.Extensions["rejected"] = result.Rejected;
            return new ObjectResult(problem) { StatusCode = 400 };
        }
        return new ObjectResult(result) { StatusCode = 202 };
    }

    /// <summary>Best effort: the readings are already stored, a bus outage must not fail the ingest.</summary>
    private async Task NotifyAsync(IngestResult result)
    {
        if (result.LatestTemperatures.Count == 0) return;
        try
        {
            await observed.PublishAsync(result.LatestTemperatures.Select(t => new OsitoPolar.Shared.Events.Events.EquipmentTemperatureObserved
            { EquipmentId = t.EquipmentId, Temperature = t.Value, ObservedAt = DateTime.SpecifyKind(t.Ts, DateTimeKind.Utc) }).ToList(),
                HttpContext.RequestAborted);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "EquipmentTemperatureObserved publish failed; Equipment will catch up on the next batch.");
        }
    }

    private static ObjectResult Fail(int status, string title, string? detail = null) =>
        new(new ProblemDetails { Status = status, Title = title, Detail = detail }) { StatusCode = status };
}

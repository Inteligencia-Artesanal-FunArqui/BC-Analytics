using MassTransit;
using OsitoPolar.Shared.Events.Events;

namespace OsitoPolar.Analytics.Service.Telemetry.Application;

/// <summary>
/// Consumes readings recorded by Equipment. Redelivery is safe: the unique
/// (equipment, metric, ts) key is the dedupe, duplicates are counted and ignored.
/// </summary>
public class EquipmentReadingsRecordedConsumer(TelemetryIngestionService ingestion) : IConsumer<EquipmentReadingsRecorded>
{
    public async Task Consume(ConsumeContext<EquipmentReadingsRecorded> context) =>
        await HandleAsync(ingestion, context.Message, context.CancellationToken);

    public static Task<IngestResult> HandleAsync(TelemetryIngestionService ingestion, EquipmentReadingsRecorded evt, CancellationToken ct = default)
    {
        var inputs = evt.Readings.Select(r => new ReadingInput(
            evt.EquipmentId, r.Metric, r.Value, r.Unit,
            new DateTimeOffset(DateTime.SpecifyKind(r.Timestamp, DateTimeKind.Utc)), r.Quality)).ToList();
        return ingestion.IngestAsync(inputs, ct);
    }
}

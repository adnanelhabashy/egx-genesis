using EgxGenesis.Modules.Records;

namespace EgxGenesis.Modules.Integrations;

/// <summary>Lets the Records module (ADR-0059) open an Incident for an exhausted document push,
/// retention drift or search-index miss without referencing Integrations (no dependency cycle).
/// The Incident source is idempotent per source key; detail holds only outcome and error code.</summary>
internal sealed class DocumentIncidentSink(IIncidents incidents) : IDocumentIncidentSink
{
    public Task OpenAsync(Guid applicationId, string sourceKey, int attempt, string outcome,
        string errorCode, CancellationToken cancellationToken = default) =>
        incidents.OpenAsync(applicationId, new IncidentSource(
            "attachment_document", sourceKey, null, null, null, attempt, outcome, errorCode),
            cancellationToken);
}

namespace EgxGenesis.Modules.Applications;

/// <summary>
/// The Applications module's seam onto Integrations' Data Operation validation (#93): a Data
/// Operation Draft is validated at Publish against its Data Source and SQL without Applications
/// referencing Integrations. Implemented in Integrations and registered in DI.
/// </summary>
public interface IDataOperationValidator
{
    Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId, string content,
        CancellationToken cancellationToken = default);
}

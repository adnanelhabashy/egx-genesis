using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Export;
using EgxGenesis.Modules.Applications;

namespace EgxGenesis.Api;

/// <summary>Calls the worker's /internal/workflows/import route as the platform-internal Service
/// Identity (#89, #225). The Api host never writes an Elsa Definition Version itself.</summary>
public sealed class WorkflowImportClient(HttpClient http, IConfiguration configuration,
    Func<CancellationToken, Task<string>> internalToken) : IWorkflowImportClient
{
    public const string HttpClientName = "EgxGenesis.WorkflowImports";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(configuration["Platform:WorkerUrl"])
        && !string.IsNullOrWhiteSpace(configuration["Platform:InternalClient:ClientSecret"]);

    public async Task<IReadOnlyList<WorkflowReleasePin>> ImportAsync(Guid applicationId,
        IReadOnlyList<PackageWorkflow> workflows, CancellationToken cancellationToken = default)
    {
        // A package with Workflows cannot be imported without the worker and the
        // platform-internal client secret (#225); the caller answers 400 before writing anything.
        if (!IsConfigured)
            throw new PublisherNotConfiguredException();
        var workerUrl = configuration["Platform:WorkerUrl"]!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(new Uri(workerUrl), "/internal/workflows/import"))
        {
            Content = JsonContent.Create(new { applicationId, workflows }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await internalToken(cancellationToken));
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var failure = await response.Content.ReadFromJsonAsync<ImportFailure>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
            throw new ImportedReleaseInvalidException(failure?.Errors ?? ["The worker refused the Workflow."]);
        }
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The workflow import returned {(int)response.StatusCode}.");
        var body = await response.Content.ReadFromJsonAsync<ImportResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
        return body?.Pins ?? [];
    }

    private sealed record ImportResponse(WorkflowReleasePin[] Pins);

    private sealed record ImportFailure(string Error, string[] Errors);
}

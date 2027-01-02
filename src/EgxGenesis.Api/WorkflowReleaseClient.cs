using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Applications;

namespace EgxGenesis.Api;

/// <summary>Calls the dev/test Studio host as the platform Release Service Identity.</summary>
public sealed class WorkflowReleaseClient(HttpClient http, string? studioUrl,
    Func<CancellationToken, Task<string>> internalToken)
{
    public const string HttpClientName = "EgxGenesis.WorkflowReleases";

    /// <summary>Every Workflow's Draft beside the one the active Release runs (#527).</summary>
    public async Task<IReadOnlyList<WorkflowReview>> ReviewAsync(Guid applicationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(studioUrl))
            return [];
        using var request = await RequestAsync("/internal/workflows/review", applicationId, cancellationToken);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Studio Review returned {(int)response.StatusCode}.");
        return await response.Content.ReadFromJsonAsync<WorkflowReview[]>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken) ?? [];
    }

    private async Task<HttpRequestMessage> RequestAsync(string path, Guid applicationId,
        CancellationToken cancellationToken)
    {
        var token = await internalToken(cancellationToken);
        return new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(studioUrl!), path))
        {
            Content = JsonContent.Create(new { applicationId }),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
    }

    public async Task<IReadOnlyList<WorkflowReleasePin>> PublishAsync(Guid applicationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(studioUrl))
            return [];
        using var request = await RequestAsync("/internal/workflows/publish", applicationId, cancellationToken);
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var failure = await response.Content.ReadFromJsonAsync<StudioPublishFailure>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
            throw new InvalidWorkflowException(failure?.Errors ?? [], failure?.Error ?? "invalid_workflow",
                failure?.Workflow);
        }
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Studio Publish returned {(int)response.StatusCode}.");
        return await response.Content.ReadFromJsonAsync<WorkflowReleasePin[]>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken) ?? [];
    }

    public sealed record WorkflowReview(string DefinitionId, string Name, string? Draft, string? Active);

    public sealed class InvalidWorkflowException(IReadOnlyList<string> errors, string error = "invalid_workflow",
        string? workflow = null) : Exception
    {
        public IReadOnlyList<string> Errors { get; } = errors;
        public string Error { get; } = error;
        public string? Workflow { get; } = workflow;
    }

    private sealed record StudioPublishFailure(string Error, string[] Errors, string? Workflow = null);
}

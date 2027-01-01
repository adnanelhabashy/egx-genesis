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

    public async Task<IReadOnlyList<WorkflowReleasePin>> PublishAsync(Guid applicationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(studioUrl))
            return [];
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(new Uri(studioUrl), "/internal/workflows/publish"))
        {
            Content = JsonContent.Create(new { applicationId }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await internalToken(cancellationToken));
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

    public sealed class InvalidWorkflowException(IReadOnlyList<string> errors, string error = "invalid_workflow",
        string? workflow = null) : Exception
    {
        public IReadOnlyList<string> Errors { get; } = errors;
        public string Error { get; } = error;
        public string? Workflow { get; } = workflow;
    }

    private sealed record StudioPublishFailure(string Error, string[] Errors, string? Workflow = null);
}

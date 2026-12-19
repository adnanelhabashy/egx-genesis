using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api;

/// <summary>Calls the worker's /internal/ddl route as the platform-internal Service
/// Identity (#89, #98). The API host never holds the DDL login.</summary>
public sealed class DdlClient(HttpClient http, Uri? workerUrl,
    Func<CancellationToken, Task<string>> internalToken) : IManagedTableDdl
{
    public const string HttpClientName = "EgxGenesis.Ddl";

    public Task<DdlCallResult> ApplyAsync(Guid applicationId, string entityKey, int dataModelVersion,
        string definition, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(definition);
        return SendAsync("/internal/ddl", new
        {
            applicationId,
            entityKey,
            dataModelVersion,
            definition = document.RootElement.Clone(),
        }, cancellationToken);
    }

    public Task<DdlCallResult> PlanAsync(Guid applicationId, string entityKey, int dataModelVersion,
        string definition, string previousDefinition, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(definition);
        using var previous = JsonDocument.Parse(previousDefinition);
        return SendAsync("/internal/ddl/plan", new
        {
            applicationId,
            entityKey,
            dataModelVersion,
            definition = document.RootElement.Clone(),
            previousDefinition = previous.RootElement.Clone(),
        }, cancellationToken);
    }

    public Task<DdlCallResult> CleanupAsync(Guid applicationId, string entityKey, string field,
        Guid actorId, CancellationToken cancellationToken) =>
        SendAsync("/internal/ddl/cleanup", new { applicationId, entityKey, field, actorId }, cancellationToken);

    private async Task<DdlCallResult> SendAsync(string path, object body, CancellationToken cancellationToken)
    {
        if (workerUrl is null)
            return new DdlCallResult(false, 502, "ddl_failed", "Platform:WorkerUrl is not configured for Managed Tables.");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(workerUrl, path))
            {
                Content = JsonContent.Create(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await internalToken(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new DdlCallResult(true, (int)response.StatusCode, null, null);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            string? error = null, message = null;
            try
            {
                using var parsed = JsonDocument.Parse(text);
                if (parsed.RootElement.TryGetProperty("error", out var code))
                    error = code.GetString();
                if (parsed.RootElement.TryGetProperty("message", out var detail))
                    message = detail.GetString();
            }
            catch (JsonException)
            {
                // A non-JSON proxy error still becomes the failure message.
            }
            return new DdlCallResult(false, (int)response.StatusCode, error,
                message ?? (string.IsNullOrWhiteSpace(text) ? null : text));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new DdlCallResult(false, 502, "ddl_failed", exception.Message);
        }
    }

    public async Task<bool> CreateViewAsync(ReportingViewDdlRequest view, CancellationToken cancellationToken)
    {
        if (workerUrl is null)
            return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(workerUrl, "/internal/ddl/views"))
            {
                Content = JsonContent.Create(new
                {
                    applicationId = view.ApplicationId,
                    releaseNo = view.ReleaseNo,
                    viewName = view.ViewName,
                    sql = view.Sql,
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await internalToken(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    // #225: the Applications module's seam onto this client, so an imported Release's Managed
    // Tables go through the worker's DDL login exactly as a Publish does.
    async Task<ManagedTableDdlResult> IManagedTableDdl.PlanAsync(Guid applicationId, string entityKey,
        int dataModelVersion, string definition, string previousDefinition,
        CancellationToken cancellationToken) =>
        Managed(await PlanAsync(applicationId, entityKey, dataModelVersion, definition, previousDefinition,
            cancellationToken));

    async Task<ManagedTableDdlResult> IManagedTableDdl.ApplyAsync(Guid applicationId, string entityKey,
        int dataModelVersion, string definition, CancellationToken cancellationToken) =>
        Managed(await ApplyAsync(applicationId, entityKey, dataModelVersion, definition, cancellationToken));

    private static ManagedTableDdlResult Managed(DdlCallResult result) =>
        new(result.Success, result.StatusCode, result.Error, result.Message);
}

public sealed record DdlCallResult(bool Success, int StatusCode, string? Error, string? Message);

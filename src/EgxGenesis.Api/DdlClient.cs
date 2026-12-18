using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api;

/// <summary>Calls the worker's /internal/ddl route as the platform-internal Service
/// Identity (#89, #98). The API host never holds the DDL login.</summary>
public sealed class DdlClient(HttpClient http, Uri? workerUrl,
    Func<CancellationToken, Task<string>> internalToken)
{
    public const string HttpClientName = "EgxGenesis.Ddl";

    public async Task<DdlCallResult> ApplyAsync(Guid applicationId, string entityKey, int dataModelVersion,
        string definition, CancellationToken cancellationToken)
    {
        if (workerUrl is null)
            return new DdlCallResult(false, 502, "ddl_failed", "Platform:WorkerUrl is not configured for Managed Tables.");
        try
        {
            using var document = JsonDocument.Parse(definition);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(workerUrl, "/internal/ddl"))
            {
                Content = JsonContent.Create(new
                {
                    applicationId,
                    entityKey,
                    dataModelVersion,
                    definition = document.RootElement.Clone(),
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await internalToken(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new DdlCallResult(true, (int)response.StatusCode, null, null);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            string? error = null, message = null;
            try
            {
                using var parsed = JsonDocument.Parse(body);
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
                message ?? (string.IsNullOrWhiteSpace(body) ? null : body));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or TaskCanceledException)
        {
            return new DdlCallResult(false, 502, "ddl_failed", exception.Message);
        }
    }

    public async Task<DdlCallResult> PlanAsync(Guid applicationId, string entityKey, int dataModelVersion,
        string definition, string previousDefinition, CancellationToken cancellationToken)
    {
        if (workerUrl is null)
            return new DdlCallResult(false, 502, "ddl_failed", "Platform:WorkerUrl is not configured for Managed Tables.");
        try
        {
            using var document = JsonDocument.Parse(definition);
            using var previous = JsonDocument.Parse(previousDefinition);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(workerUrl, "/internal/ddl/plan"))
            {
                Content = JsonContent.Create(new
                {
                    applicationId,
                    entityKey,
                    dataModelVersion,
                    definition = document.RootElement.Clone(),
                    previousDefinition = previous.RootElement.Clone(),
                }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await internalToken(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new DdlCallResult(true, (int)response.StatusCode, null, null);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            string? error = null, message = null;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("error", out var code))
                    error = code.GetString();
                if (parsed.RootElement.TryGetProperty("message", out var detail))
                    message = detail.GetString();
            }
            catch (JsonException)
            {
            }
            return new DdlCallResult(false, (int)response.StatusCode, error,
                message ?? (string.IsNullOrWhiteSpace(body) ? null : body));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new DdlCallResult(false, 502, "ddl_failed", exception.Message);
        }
    }

    public async Task<DdlCallResult> CleanupAsync(Guid applicationId, string entityKey, string field,
        Guid actorId, CancellationToken cancellationToken)
    {
        if (workerUrl is null)
            return new DdlCallResult(false, 502, "ddl_failed", "Platform:WorkerUrl is not configured for Managed Tables.");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(workerUrl, "/internal/ddl/cleanup"))
            {
                Content = JsonContent.Create(new { applicationId, entityKey, field, actorId }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await internalToken(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new DdlCallResult(true, (int)response.StatusCode, null, null);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            string? error = null, message = null;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("error", out var code))
                    error = code.GetString();
                if (parsed.RootElement.TryGetProperty("message", out var detail))
                    message = detail.GetString();
            }
            catch (JsonException)
            {
            }
            return new DdlCallResult(false, (int)response.StatusCode, error,
                message ?? (string.IsNullOrWhiteSpace(body) ? null : body));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or TaskCanceledException)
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
}

public sealed record DdlCallResult(bool Success, int StatusCode, string? Error, string? Message);

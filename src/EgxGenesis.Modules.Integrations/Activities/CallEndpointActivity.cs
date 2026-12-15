using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace EgxGenesis.Modules.Integrations.Activities;

/// <summary>The result of calling another Application's Endpoint in-process (#89).</summary>
public sealed record EndpointCallResult(int StatusCode, string Body);

/// <summary>Resolves the Service Identity and target Endpoint and executes the call through
/// the runtime target seam. Implemented by the Endpoints module, which owns the RouteTable
/// and the dispatcher targets.</summary>
public interface IEndpointCaller
{
    Task<EndpointCallResult> CallAsync(string serviceKey, string applicationSlug, string path,
        string? body, CancellationToken cancellationToken = default);
}

/// <summary>Calls another Application's published Endpoint as a Service Identity (ADR-0012,
/// ADR-0032, #89): the Activity is the supported cross-Application call path. The Service
/// Identity must hold a grant on the matched Endpoint; the call is audited under the service.</summary>
[Activity(Category = "EGX Genesis", DisplayName = "Call Endpoint",
    Description = "Calls another Application's published Endpoint as a Service Identity.")]
public sealed class CallEndpointActivity : Activity
{
    [Input(DisplayName = "Service key", Description = "The Service Identity key that makes the call.")]
    public Input<string> ServiceKey { get; set; } = default!;

    [Input(DisplayName = "Application", Description = "The target Application's slug.")]
    public Input<string> ApplicationSlug { get; set; } = default!;

    [Input(DisplayName = "Path", Description = "The target Endpoint path, e.g. orders/{id}.")]
    public Input<string> Path { get; set; } = default!;

    [Input(DisplayName = "Body", Description = "The JSON request body; empty calls with GET.")]
    public Input<string> Body { get; set; } = default!;

    public Output<EndpointCallResult> Result { get; set; } = new();

    public Output<int> StatusCode { get; set; } = new();

    public Output<string> ResponseBody { get; set; } = new();

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var serviceKey = ServiceKey is null ? null : context.Get(ServiceKey);
        var applicationSlug = ApplicationSlug is null ? null : context.Get(ApplicationSlug);
        var path = Path is null ? null : context.Get(Path);
        if (string.IsNullOrWhiteSpace(serviceKey) || string.IsNullOrWhiteSpace(applicationSlug)
            || string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException(
                "The Call Endpoint ServiceKey, ApplicationSlug and Path inputs are required.");
        var body = Body is null ? null : context.Get(Body);

        var result = await context.GetRequiredService<IEndpointCaller>().CallAsync(
            serviceKey.Trim(), applicationSlug.Trim(), path.Trim(), body, context.CancellationToken);
        context.Set(StatusCode, result.StatusCode);
        context.Set(ResponseBody, result.Body);
        context.Set(Result, result);
        await context.CompleteActivityAsync();
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Plugins;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.StudioHost;

/// <summary>Filters the Elsa Activity descriptor list per Application (#163, ADR-0056): an
/// Activity contributed by a Code Plugin appears only where the Admin enabled that plugin.
/// The request Application is the host ApplicationHost resolves, never X-Tenant-Id.</summary>
internal sealed class PluginDescriptorFilter(RequestDelegate next)
{
    private const string DescriptorPath = "/elsa/api/descriptors/activities";

    public async Task InvokeAsync(HttpContext context, IApplications applications, PluginRegistry plugins)
    {
        if (!HttpMethods.IsGet(context.Request.Method)
            || !string.Equals(context.Request.Path.Value, DescriptorPath, StringComparison.OrdinalIgnoreCase)
            || ApplicationHost.ApplicationOf(context) is not { } application)
        {
            await next(context);
            return;
        }

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = original;
        }

        buffer.Position = 0;
        if (context.Response.StatusCode != StatusCodes.Status200OK)
        {
            await buffer.CopyToAsync(original, context.RequestAborted);
            return;
        }

        byte[]? filtered = null;
        try
        {
            var body = await JsonNode.ParseAsync(buffer, cancellationToken: context.RequestAborted);
            if (body?["items"] is JsonArray items)
            {
                var enabled = (await applications.GetEnabledPluginsAsync(application.Id, context.RequestAborted))
                    .Select(plugin => plugin.PluginId)
                    .ToHashSet(StringComparer.Ordinal);
                for (var index = items.Count - 1; index >= 0; index--)
                {
                    if (items[index]?["typeName"]?.GetValue<string>() is { } typeName
                        && plugins.TryGetPlugin(typeName, out var plugin)
                        && !enabled.Contains(plugin.Manifest.Id))
                        items.RemoveAt(index);
                }
                filtered = JsonSerializer.SerializeToUtf8Bytes(body);
            }
        }
        catch (JsonException)
        {
            // Not our shape: pass the host's answer through unchanged.
        }

        if (filtered is null)
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(original, context.RequestAborted);
            return;
        }
        context.Response.ContentLength = filtered.Length;
        await original.WriteAsync(filtered, context.RequestAborted);
    }
}

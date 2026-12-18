using System.IO.Compression;
using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Export;

namespace EgxGenesis.Api;

public static class ExportEndpoints
{
    public static IEndpointRouteBuilder MapExportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/admin/applications/{applicationId:guid}/packages",
            async (Guid applicationId, int releaseNo, HttpContext context,
                ApplicationPackage packages) =>
            {
                byte[] zip;
                try
                {
                    zip = await packages.ExportAsync(applicationId, releaseNo, context.RequestAborted);
                }
                catch (ReleaseNotFoundException)
                {
                    return Results.NotFound(new { error = "release_not_found" });
                }
                catch (ReleaseIncompleteException)
                {
                    return Results.Conflict(new { error = "release_incomplete" });
                }
                catch (ReleaseInvalidException exception)
                {
                    return Results.Conflict(new { error = "release_invalid", errors = exception.Errors });
                }

                string slug;
                string contentSha256;
                using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
                using (var manifestStream = archive.GetEntry("manifest.json")!.Open())
                using (var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: context.RequestAborted))
                {
                    var root = manifest.RootElement;
                    slug = root.GetProperty("application").GetProperty("key").GetString()!;
                    contentSha256 = root.GetProperty("contentSha256").GetString()!;
                }

                await BffEndpoints.RecordAuditAsync(context, context.User, "package.exported",
                    new Dictionary<string, string?>
                    {
                        ["application"] = applicationId.ToString(),
                        ["releaseNo"] = releaseNo.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["contentSha256"] = contentSha256,
                    });
                context.Response.Headers.ContentDisposition =
                    $"attachment; filename=\"{slug}-{releaseNo}.zip\"";
                return Results.File(zip, "application/zip");
            }).RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        return app;
    }
}

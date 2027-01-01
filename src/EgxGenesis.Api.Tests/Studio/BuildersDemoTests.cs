using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Api.Tests.Reporting;
using EgxGenesis.Modules.Applications;
using Xunit.Abstractions;

namespace EgxGenesis.Api.Tests.Studio;

/// <summary>
/// #107, the Phase 5 exit proof: a new Application with a Managed Table, a Grid, a Dashboard and a
/// Report is built, published and rolled back with no software release. Suite=All.
/// </summary>
[Collection("Postgres")]
[Trait("Suite", "All")]
public sealed class BuildersDemoTests(BuildersDemoFixture fixture, ITestOutputHelper output)
    : IClassFixture<BuildersDemoFixture>
{
    private const string Layout =
        """
        <Report Width="6.5in" Name="PurchaseRequests">
          <Items>
            <DetailSection Name="detailSection">
              <Items>
                <TextBox Name="reason" Left="0in" Top="0in" Width="3in" Height="0.3in" Value="=Fields.reason" />
                <TextBox Name="amount" Left="3in" Top="0in" Width="2in" Height="0.3in" Value="=Fields.amount" />
              </Items>
            </DetailSection>
          </Items>
        </Report>
        """;

    [Fact]
    public async Task Full_flow()
    {
        using var summary = JsonDocument.Parse(await RunBrowserAsync(fixture.ApplicationA, "build",
            () => fixture.SeedRecordsAsync(fixture.ApplicationA)));
        var root = summary.RootElement;

        Assert.Equal(1, root.GetProperty("grid").GetProperty("rows").GetInt32());
        Assert.True(root.GetProperty("grid").GetProperty("exportBytes").GetInt32() > 0);
        Assert.Equal(1000, root.GetProperty("dashboard").GetProperty("total").GetInt32());
        Assert.True(root.GetProperty("page").GetProperty("rtl").GetBoolean());
        Assert.Equal(["amount", "reason"], root.GetProperty("secondUser").GetProperty("columns")
            .EnumerateArray().Select(column => column.GetString()));
        Assert.Equal("ltr", root.GetProperty("secondUser").GetProperty("dir").GetString());

        // The .xlsx is compressed, so its text is checked here and not in the browser's log.
        var creatorExport = WorkbookText(root.GetProperty("grid").GetProperty("export"));
        Assert.Contains("Disclosure request", creatorExport);
        Assert.Contains("pending", creatorExport);
        Assert.DoesNotContain("Office chairs", creatorExport);
        var viewerExport = WorkbookText(root.GetProperty("secondUser").GetProperty("export"));
        Assert.Contains("Disclosure request", viewerExport);
        Assert.Contains("Office chairs", viewerExport);
        foreach (var hidden in new[] { "status", "pending", "approved" })
            Assert.DoesNotContain(hidden, viewerExport, StringComparison.OrdinalIgnoreCase);

        var rendered = root.GetProperty("report").GetProperty("rendered");
        if (ReportingFixture.MirrorAvailable)
            Assert.True(rendered.GetBoolean());
        else
        {
            Assert.Equal(JsonValueKind.Null, rendered.ValueKind);
            output.WriteLine("report.rendered = null: the Telerik mirror is not available, so the Report was "
                + "built, published and opened, but its rendering was NOT checked (AC-20 is not proven by this run).");
        }

        Assert.Equal([1, 2], await fixture.ReleasesAsync(fixture.ApplicationA));
    }

    [Fact]
    public async Task Rollback_after_migration()
    {
        var application = await fixture.CreateApplicationAsync("Builders rollback");
        var design = new Uri(fixture.PlatformOrigin, $"/api/design/applications/{application.Slug}/");
        var records = new Uri(fixture.RuntimeOrigin(application), "/api/records/PurchaseRequest");
        using var studio = await fixture.LoginAsync(fixture.PlatformOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var runtime = await fixture.LoginAsync(fixture.RuntimeOrigin(application),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);

        await SaveAsync(studio, design, "DataModel/PurchaseRequest", Model(notes: false), 0);
        await SaveAsync(studio, design, "RolePermissions/operations", Role(notes: false), 0);
        await SaveAsync(studio, design, "RolePermissions/viewer", """{"permissions":[]}""", 0);
        Assert.Equal(1, await ReleaseAsync(studio, new Uri(design, "publish")));
        var old = await CreateRecordAsync(runtime, records,
            new { amount = 1000, reason = "Disclosure request", status = "pending" });

        await SaveAsync(studio, design, "DataModel/PurchaseRequest", Model(notes: true), 1);
        await SaveAsync(studio, design, "RolePermissions/operations", Role(notes: true), 1);
        Assert.Equal(2, await ReleaseAsync(studio, new Uri(design, "publish")));
        var newer = await CreateRecordAsync(runtime, records,
            new { amount = 5, reason = "Pens", status = "pending", notes = "Blue" });
        Assert.Equal("Blue", (await ReadAsync(runtime, records, newer)).GetProperty("notes").GetString());

        // Only a Reviewer rolls back, and only with a reason; a refusal changes nothing.
        using (var viewer = await fixture.LoginAsync(fixture.PlatformOrigin,
                   KeycloakRealm.ViewerUsername, KeycloakRealm.ViewerPassword))
        using (var refused = await ManagedMigrationRouteTests.SendAsync(viewer, HttpMethod.Post,
                   new Uri(design, "rollback"), new { releaseNo = 1, reason = "Not allowed" }))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using (var noReason = await ManagedMigrationRouteTests.SendAsync(studio, HttpMethod.Post,
                   new Uri(design, "rollback"), new { releaseNo = 1, reason = " " }))
            Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        Assert.Equal("Blue", (await ReadAsync(runtime, records, newer)).GetProperty("notes").GetString());

        Assert.Equal(1, await ReleaseAsync(studio, new Uri(design, "rollback"),
            new { releaseNo = 1, reason = "The notes field was not agreed" }));

        var data = await ReadAsync(runtime, records, old);
        Assert.Equal(1000, data.GetProperty("amount").GetDecimal());
        Assert.Equal("Disclosure request", data.GetProperty("reason").GetString());
        Assert.Equal("pending", data.GetProperty("status").GetString());
        // Release 1's Data Model is active again: a write with the later field is refused.
        using var late = await ManagedMigrationRouteTests.SendAsync(runtime, HttpMethod.Post, records,
            new { amount = 1, reason = "Late", status = "pending", notes = "x" });
        Assert.False(late.IsSuccessStatusCode, await late.Content.ReadAsStringAsync());
        Assert.Equal([1, 2], await fixture.ReleasesAsync(application));
    }

    /// <summary>#503, checkpoint 8 E1 to E3: request, approve, start and cut over, by screens only.</summary>
    [Fact]
    public async Task Storage_switch()
    {
        var application = await fixture.CreateApplicationAsync("Storage switch demo");
        var design = new Uri(fixture.PlatformOrigin, $"/api/design/applications/{application.Slug}/");
        using var studio = await fixture.LoginAsync(fixture.PlatformOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await SaveAsync(studio, design, "DataModel/PurchaseRequest", Model(notes: false, "record_store"), 0);
        await SaveAsync(studio, design, "RolePermissions/operations", Role(notes: false), 0);
        await SaveAsync(studio, design, "RolePermissions/viewer", """{"permissions":[]}""", 0);

        using var summary = JsonDocument.Parse(await RunBrowserAsync(application, "storage-switch", async () =>
        {
            var records = new Uri(fixture.RuntimeOrigin(application), "/api/records/PurchaseRequest");
            using var runtime = await fixture.LoginAsync(fixture.RuntimeOrigin(application),
                KeycloakRealm.Username, KeycloakRealm.UserPassword);
            await CreateRecordAsync(runtime, records,
                new { amount = 1000, reason = "Disclosure request", status = "pending" });
            await CreateRecordAsync(runtime, records,
                new { amount = 250, reason = "Office chairs", status = "approved" });
        }));

        string[] Rows(string name) => [.. summary.RootElement.GetProperty("records").GetProperty(name)
            .EnumerateArray().Select(row => row.GetString()!)];
        var before = Rows("before");
        Assert.Equal(2, before.Length);
        Assert.Contains("Disclosure request", before[0]);
        Assert.Contains("Office chairs", before[1]);
        Assert.Equal(before, Rows("after"));
        Assert.Equal(before, Rows("published"));
        Assert.Equal(2, await fixture.CountPurchaseRequestsAsync(application));
        Assert.Equal([1, 2], await fixture.ReleasesAsync(application));
    }

    private static string Model(bool notes, string storage = "managed") =>
        $$"""{"storage":"{{storage}}","fields":[{"name":"amount","type":"number","required":true,"min":0},{"name":"reason","type":"string","required":true,"maxLength":200},{"name":"status","type":"string","required":true}"""
        + (notes ? """,{"name":"notes","type":"string"}]}""" : "]}");

    private static string Role(bool notes)
    {
        string[] fields = notes ? ["amount", "reason", "status", "notes"] : ["amount", "reason", "status"];
        return JsonSerializer.Serialize(new
        {
            permissions = new object[]
                {
                    new { action = "read", entity = "PurchaseRequest" },
                    new { action = "create", entity = "PurchaseRequest" },
                }
                .Concat(fields.SelectMany(field => new object[]
                {
                    new { action = "read", entity = "PurchaseRequest", field },
                    new { action = "write", entity = "PurchaseRequest", field },
                })),
        });
    }

    private static async Task SaveAsync(HttpClient browser, Uri design, string definition, string content, int revision)
    {
        using var response = await ManagedMigrationRouteTests.SendAsync(browser, HttpMethod.Put,
            new Uri(design, $"definitions/{definition}"), new { content, expectedRevision = revision });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task<int> ReleaseAsync(HttpClient browser, Uri url, object? body = null)
    {
        using var response = await ManagedMigrationRouteTests.SendAsync(browser, HttpMethod.Post, url, body);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("release").GetInt32();
    }

    private static async Task<Guid> CreateRecordAsync(HttpClient browser, Uri records, object data)
    {
        using var response = await ManagedMigrationRouteTests.SendAsync(browser, HttpMethod.Post, records, data);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ReadAsync(HttpClient browser, Uri records, Guid id)
    {
        using var response = await browser.GetAsync($"{records}/{id}");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
    }

    private static string WorkbookText(JsonElement base64)
    {
        using var archive = new ZipArchive(new MemoryStream(base64.GetBytesFromBase64()));
        var text = new StringBuilder();
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            text.AppendLine(reader.ReadToEnd());
        }
        return text.ToString();
    }

    private async Task<string> RunBrowserAsync(ApplicationInfo application, string flow, Func<Task> seedAsync)
    {
        var start = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(Path.Combine(BuildersDemoFixture.RepoRoot, "web", "tests", "builders-demo.mjs"));
        using var browser = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var errors = browser.StandardError.ReadToEndAsync();
        var last = "";
        try
        {
            await browser.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                designUrl = new Uri(fixture.PlatformOrigin, "/studio.html").ToString(),
                loginUrl = new Uri(fixture.PlatformOrigin, "/bff/login?returnUrl=%2Fstudio.html").ToString(),
                runtimeUrl = new Uri(fixture.RuntimeOrigin(application), "/runtime.html").ToString(),
                keycloakUrl = KeycloakRealm.BaseUrl,
                username = KeycloakRealm.Username,
                password = KeycloakRealm.UserPassword,
                secondUsername = KeycloakRealm.ViewerUsername,
                secondPassword = KeycloakRealm.ViewerPassword,
                adminUsername = "sara.adel",
                adminPassword = "sara-dev-only",
                flow,
                application = new { id = application.Id, slug = application.Slug, name = application.Name },
                reportLayout = Layout,
                telerik = ReportingFixture.MirrorAvailable,
                screenshots = Environment.GetEnvironmentVariable("EGX_DEMO_SCREENSHOTS"),
            }).AsMemory(), timeout.Token);
            await browser.StandardInput.FlushAsync(timeout.Token);
            while (await browser.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                last = line;
                if (line != """{"event":"release-published"}""")
                    continue;
                await seedAsync();
                await browser.StandardInput.WriteLineAsync("seeded".AsMemory(), timeout.Token);
                await browser.StandardInput.FlushAsync(timeout.Token);
            }
            await browser.WaitForExitAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            if (!browser.HasExited)
                browser.Kill(entireProcessTree: true);
            Assert.Fail($"The browser flow stopped early ({exception.Message}):\n{await errors}");
        }
        finally
        {
            if (!browser.HasExited)
                browser.Kill(entireProcessTree: true);
        }
        Assert.True(browser.ExitCode == 0, await errors);
        return last;
    }
}

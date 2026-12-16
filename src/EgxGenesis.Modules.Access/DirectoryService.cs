using System.Net;
using System.Text.Json;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Access;

/// <summary>People facts from the directory (ADR-0016): resolves the AD manager DN that arrives as
/// a claim to the Keycloak user the platform stores on a Human Task (#166).</summary>
public interface IDirectory
{
    Task<Guid?> FindByDistinguishedNameAsync(string distinguishedName, CancellationToken cancellationToken = default);
    Task<Guid?> FindByIdAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>The raw manager claim (an AD distinguished name) of a stored user, so a
    /// Workflow start can carry it (#166, #178). Null when the user or the attribute is absent.</summary>
    Task<string?> FindManagerDistinguishedNameAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>The user's email address, or null when the user is unknown or has none. The
    /// relay worker resolves it at send time; it is never stored on the outbox (#82).</summary>
    Task<string?> FindEmailByIdAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DirectoryUser>> SearchAsync(string query, int take, CancellationToken cancellationToken = default);

    /// <summary>One user's display facts (name, username, department) for admin screens; null when unknown.</summary>
    Task<DirectoryUser?> FindUserByIdAsync(Guid userId, CancellationToken cancellationToken = default)
        => Task.FromResult<DirectoryUser?>(null);

    /// <summary>Directory groups by name, for the Admin picker (#215). Keycloak's
    /// <c>view-users</c> role also permits the group search, so the service account stays
    /// least-privileged.</summary>
    Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(string query, int take,
        CancellationToken cancellationToken = default);
}

public sealed record DirectoryUser(Guid Id, string Username, string? Name, string? Department = null);

/// <summary>A directory group. The platform's grants name groups, and the session's
/// <c>groups</c> claim carries group names (ADR-0015), so the name is the identity.</summary>
public sealed record DirectoryGroup(string Name);

/// <summary>
/// Keycloak Admin REST client for the directory service account. It authenticates with client
/// credentials for <c>egx-directory</c>, whose secret is the reference
/// <c>directory-client-secret</c> and whose only role is <c>view-users</c>.
/// </summary>
public sealed class DirectoryService(
    string keycloakAdminUrl,
    string realm,
    ISecretStore secrets,
    HttpClient? http = null) : IDirectory
{
    private const string ClientId = "egx-directory";
    private const string SecretReference = "directory-client-secret";
    private readonly HttpClient http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

    private string BaseUrl => keycloakAdminUrl.TrimEnd('/');
    private string AdminBase => $"{BaseUrl}/admin/realms/{Uri.EscapeDataString(realm)}";

    public async Task<Guid?> FindByDistinguishedNameAsync(string distinguishedName,
        CancellationToken cancellationToken = default)
    {
        var name = DirectoryProfile.CommonName(distinguishedName)?.Trim();
        // Not a DN with a CN: searching the raw value could match anything, so fail closed.
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, distinguishedName, StringComparison.Ordinal))
            return null;
        // Keycloak's search= is a substring match, so the CN must equal the whole display
        // name or username: "Ali" must never resolve to "Alice Ahmed" and disclose the task
        // to her. Several exact matches are ambiguous and stay unresolved too.
        var users = await SearchAsync(name, 10, cancellationToken);
        var matches = users.Where(user =>
            string.Equals(user.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(user.Username.Trim(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }

    public async Task<Guid?> FindByIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        using var document = await UserAsync(userId, cancellationToken);
        return document is not null
            && Guid.TryParse(document.RootElement.GetProperty("id").GetString(), out var id) ? id : null;
    }

    public async Task<string?> FindEmailByIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        using var document = await UserAsync(userId, cancellationToken);
        var email = document is null ? null : Text(document.RootElement, "email")?.Trim();
        return string.IsNullOrWhiteSpace(email) ? null : email;
    }

    public async Task<DirectoryUser?> FindUserByIdAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        using var document = await UserAsync(userId, cancellationToken);
        return document is null ? null : ToUser(document.RootElement);
    }

    private static DirectoryUser ToUser(JsonElement user)
    {
        var name = string.Join(' ', new[] { Text(user, "firstName"), Text(user, "lastName") }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        // Keycloak stores custom attributes as string arrays; the realm's department attribute
        // is the same one the session's "department" claim comes from (DirectoryProfile).
        string? department = null;
        if (user.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object
            && attributes.TryGetProperty("department", out var value) && value.ValueKind == JsonValueKind.Array
            && value.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first
            && !string.IsNullOrWhiteSpace(first.GetString()))
            department = first.GetString();
        return new DirectoryUser(Guid.Parse(user.GetProperty("id").GetString()!),
            Text(user, "username") ?? "", string.IsNullOrWhiteSpace(name) ? null : name, department);
    }

    private async Task<JsonDocument?> UserAsync(Guid userId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{AdminBase}/users/{userId}");
        request.Headers.Authorization = new("Bearer", await TokenAsync(cancellationToken));
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    public async Task<string?> FindManagerDistinguishedNameAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{AdminBase}/users/{userId}");
        request.Headers.Authorization = new("Bearer", await TokenAsync(cancellationToken));
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.TryGetProperty("attributes", out var attributes)
            && attributes.ValueKind == JsonValueKind.Object
            && attributes.TryGetProperty("manager", out var manager)
            && manager.ValueKind == JsonValueKind.Array
            && manager.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } value
            && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
    }

    public async Task<IReadOnlyList<DirectoryUser>> SearchAsync(string query, int take,
        CancellationToken cancellationToken = default)
    {
        // Keycloak 26's q= searches user attributes (so a realm whose users carry a manager
        // attribute matches every one of them); search= is its username/name/email search.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{AdminBase}/users?search={Uri.EscapeDataString(query)}&max={take}");
        request.Headers.Authorization = new("Bearer", await TokenAsync(cancellationToken));
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

        var users = new List<DirectoryUser>();
        foreach (var user in document.RootElement.EnumerateArray())
            users.Add(ToUser(user));
        return users;
    }

    public async Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(string query, int take,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{AdminBase}/groups?search={Uri.EscapeDataString(query)}&max={take}&briefRepresentation=true");
        request.Headers.Authorization = new("Bearer", await TokenAsync(cancellationToken));
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

        var groups = new List<DirectoryGroup>();
        foreach (var group in document.RootElement.EnumerateArray())
        {
            var name = Text(group, "name");
            if (!string.IsNullOrWhiteSpace(name))
                groups.Add(new DirectoryGroup(name));
        }
        return groups;
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        var secret = await secrets.ResolveAsync(SecretReference, cancellationToken);
        using var response = await http.PostAsync(
            $"{BaseUrl}/realms/{Uri.EscapeDataString(realm)}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = ClientId,
                ["client_secret"] = secret,
            }), cancellationToken);
        using var document = JsonDocument.Parse(
            await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("The directory service account token is missing.");
    }

    private static string? Text(JsonElement user, string property) =>
        user.TryGetProperty(property, out var value) ? value.GetString() : null;
}

public static class DirectoryRegistration
{
    /// <summary>Registers <see cref="IDirectory"/>. The settings are read when the service is
    /// first resolved, so a host without a directory only fails the Human Task that needs one.</summary>
    public static IServiceCollection AddDirectory(this IServiceCollection services,
        Microsoft.Extensions.Configuration.IConfiguration configuration)
        => services.AddSingleton<IDirectory>(sp => new DirectoryService(
            configuration["Directory:KeycloakAdminUrl"]
            ?? throw new InvalidOperationException("Directory:KeycloakAdminUrl is required (directory lookup, #166)."),
            configuration["Directory:Realm"]
            ?? throw new InvalidOperationException("Directory:Realm is required (directory lookup, #166)."),
            sp.GetRequiredService<ISecretStore>()));
}

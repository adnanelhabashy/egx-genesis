using System.Security.Cryptography;
using System.Text;

namespace EgxGenesis.Modules.Applications;

/// <summary>The Workflow's own principal (ADR-0047, #249): a Workflow reads and writes its
/// Business Records as <c>workflow:&lt;definitionKey&gt;</c>, under the Release's
/// RolePermissions. The stable id is the grantee the Release's RolePermissions name, so
/// publishing and execution agree without a directory account.</summary>
public static class WorkflowActor
{
    public static string Name(string definitionKey) => $"workflow:{definitionKey}";

    public static Guid For(string definitionKey) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(Name(definitionKey)))[..16]);
}

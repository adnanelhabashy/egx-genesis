using System.Reflection;
using EgxGenesis.Modules.Access;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.UIHints.Dropdown;

namespace EgxGenesis.Modules.Workflows;

public sealed class RoleOptionsProvider(IAccess access, ITenantAccessor tenants) : DropDownOptionsProviderBase
{
    protected override bool RefreshOnChange => true;

    public Task<IReadOnlyList<string>> GetRolesAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        access.ListRoleNamesAsync(applicationId, cancellationToken);

    protected override async ValueTask<ICollection<SelectListItem>> GetItemsAsync(
        PropertyInfo propertyInfo, object? context, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(tenants.Tenant?.Id, out var applicationId))
            return [];
        var roles = await GetRolesAsync(applicationId, cancellationToken);
        return roles.Select(role => new SelectListItem(role, role)).ToArray();
    }
}

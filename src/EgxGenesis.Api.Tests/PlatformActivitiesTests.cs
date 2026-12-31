using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.UIHints;
using Elsa.Workflows.UIHints.Dropdown;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

public class PlatformActivitiesTests
{
    [Fact]
    public void Both_hosts_register_platform_activities()
    {
        var runtime = new ServiceCollection();
        runtime.AddWorkflowEngine(PostgresTestSettings.AdminConnectionString);
        var design = new ServiceCollection();
        design.AddWorkflowDesignHost(PostgresTestSettings.AdminConnectionString, _ => { });

        Assert.Contains(runtime, d => d.ServiceType == typeof(PlatformActivitiesRegistered));
        Assert.Contains(design, d => d.ServiceType == typeof(PlatformActivitiesRegistered));
    }

    [Fact]
    public async Task EvaluateRule_is_registered_in_the_palette()
    {
        var design = new ServiceCollection();
        design.AddSingleton<IAccess>(new RoleAccess(new Dictionary<Guid, string[]>()));
        design.AddWorkflowDesignHost(PostgresTestSettings.AdminConnectionString, _ => { });
        await using var services = design.BuildServiceProvider();
        Assert.Contains(typeof(EvaluateRuleActivity),
            services.GetRequiredService<PlatformActivitiesRegistered>().Activities);

        var registry = services.GetRequiredService<IActivityRegistry>();
        await registry.RegisterAsync(typeof(EvaluateRuleActivity));
        var descriptor = registry.Find(typeof(EvaluateRuleActivity).FullName!);

        Assert.NotNull(descriptor);
        Assert.Equal("Evaluate Rule", descriptor.DisplayName);
        Assert.Equal("Rules", descriptor.Category);
        Assert.Equal("Evaluates a published Rule and stores the tagged result in a Workflow variable.",
            descriptor.Description);
    }

    [Fact]
    public async Task Input_labels_and_role_dropdown()
    {
        var applicationA = Guid.NewGuid();
        var applicationB = Guid.NewGuid();
        var access = new RoleAccess(new Dictionary<Guid, string[]>
        {
            [applicationA] = ["approver", "reviewer"],
            [applicationB] = ["application-b-role"],
        });
        var design = new ServiceCollection();
        design.AddSingleton<IAccess>(access);
        design.AddWorkflowDesignHost(PostgresTestSettings.AdminConnectionString, _ => { });
        await using var services = design.BuildServiceProvider();
        var registry = services.GetRequiredService<IActivityRegistry>();
        await registry.RegisterAsync(typeof(HumanTaskActivity));

        var descriptor = registry.Find(typeof(HumanTaskActivity).FullName!);

        Assert.NotNull(descriptor);
        Assert.Equal("Human Task", descriptor.DisplayName);
        Assert.Equal("Waits for a person to act on the step's Form and complete an allowed outcome.",
            descriptor.Description);
        var inputs = descriptor.Inputs.ToDictionary(input => input.Name);
        Assert.Equal("Form", inputs[nameof(HumanTaskActivity.FormKey)].DisplayName);
        Assert.Equal("The key of this step's Form in the Release.",
            inputs[nameof(HumanTaskActivity.FormKey)].Description);
        Assert.Equal("Allowed outcomes", inputs[nameof(HumanTaskActivity.AllowedOutcomes)].DisplayName);
        Assert.Equal(InputUIHints.DynamicOutcomes, inputs[nameof(HumanTaskActivity.AllowedOutcomes)].UIHint);
        // #524: without a hint Elsa Studio shows an empty list that nothing can be added to.
        Assert.Equal(InputUIHints.MultiText, inputs[nameof(HumanTaskActivity.CommentRequiredOutcomes)].UIHint);
        Assert.Equal("Comment required outcomes",
            inputs[nameof(HumanTaskActivity.CommentRequiredOutcomes)].DisplayName);
        Assert.Equal("Outcomes that require an Outcome Comment; leave empty for none.",
            inputs[nameof(HumanTaskActivity.CommentRequiredOutcomes)].Description);
        Assert.Equal("Record id", inputs[nameof(HumanTaskActivity.RecordId)].DisplayName);
        Assert.Contains(descriptor.Outputs, output => output.Name == nameof(HumanTaskActivity.CompletedBy));
        Assert.Contains(descriptor.Outputs, output => output.Name == nameof(HumanTaskActivity.Outcome));
        Assert.Contains(descriptor.Outputs, output => output.Name == nameof(HumanTaskActivity.CompletedAt));
        Assert.Equal("Task name", inputs[nameof(HumanTaskActivity.TaskName)].DisplayName);
        Assert.Equal("Shown in the Task Inbox.", inputs[nameof(HumanTaskActivity.TaskName)].Description);
        Assert.Equal("Assignee id", inputs[nameof(HumanTaskActivity.AssigneeId)].DisplayName);
        Assert.Equal("A named Assignment: the user id.", inputs[nameof(HumanTaskActivity.AssigneeId)].Description);
        Assert.Equal("Assignment role", inputs[nameof(HumanTaskActivity.AssignmentRole)].DisplayName);
        Assert.Equal("A Task Queue Assignment: the Application Role any holder may claim.",
            inputs[nameof(HumanTaskActivity.AssignmentRole)].Description);
        Assert.Equal("Assignment rule", inputs[nameof(HumanTaskActivity.AssignmentRule)].DisplayName);
        Assert.Equal("'user', 'role', 'requester', 'actor-of-step:<id>' or 'requesters-manager'.",
            inputs[nameof(HumanTaskActivity.AssignmentRule)].Description);
        Assert.Equal("Distinct from", inputs[nameof(HumanTaskActivity.DistinctFrom)].DisplayName);
        Assert.Equal("Comma- or semicolon-separated ids of earlier Human Task steps.",
            inputs[nameof(HumanTaskActivity.DistinctFrom)].Description);
        Assert.Equal("Escalation role", inputs[nameof(HumanTaskActivity.EscalationRole)].DisplayName);
        Assert.Equal("The Application Role that receives the task when nobody is eligible.",
            inputs[nameof(HumanTaskActivity.EscalationRole)].Description);
        Assert.Equal("Field access", inputs[nameof(HumanTaskActivity.FieldAccess)].DisplayName);
        Assert.Equal(StepFieldAccess.Hint, inputs[nameof(HumanTaskActivity.FieldAccess)].UIHint);

        var tenants = services.GetRequiredService<ITenantAccessor>();
        var optionsResolver = services.GetRequiredService<IPropertyUIHandlerResolver>();
        foreach (var property in new[] { nameof(HumanTaskActivity.AssignmentRole), nameof(HumanTaskActivity.EscalationRole) })
        {
            var input = inputs[property];
            Assert.Equal(InputUIHints.DropDown, input.UIHint);
            var initialSpecifications = Assert.IsAssignableFrom<IDictionary<string, object>>(input.UISpecifications);
            Assert.True((bool)initialSpecifications["Refresh"]);
            var initialProps = Assert.IsType<DropDownProps>(initialSpecifications[InputUIHints.DropDown]);
            Assert.Empty(Assert.IsType<SelectList>(initialProps.SelectList).Items);

            foreach (var (applicationId, expectedRoles, excludedRole) in new[]
                     {
                         (applicationA, new[] { "approver", "reviewer" }, "application-b-role"),
                         (applicationB, new[] { "application-b-role" }, "approver"),
                     })
            {
                using var tenant = tenants.PushContext(new Tenant { Id = applicationId.ToString(), Name = applicationId.ToString() });
                var specifications = await optionsResolver.GetUIPropertiesAsync(input.PropertyInfo!, null);
                var props = Assert.IsType<DropDownProps>(specifications[InputUIHints.DropDown]);
                var selectList = Assert.IsType<SelectList>(props.SelectList);
                Assert.Equal(expectedRoles, selectList.Items.Select(item => item.Value));
                Assert.DoesNotContain(selectList.Items, item => item.Value == excludedRole);
            }
        }
        Assert.Equal([applicationA, applicationB, applicationA, applicationB], access.RequestedApplications);
    }

    [Fact]
    public void Studio_registers_the_step_field_access_editor()
    {
        var services = new ServiceCollection();
        EgxGenesis.StudioHost.StudioWorkflowsRegistration.AddStudioWorkflows(services);
        using var provider = services.BuildServiceProvider();
        var handler = Assert.Single(provider.GetServices<Elsa.Studio.Contracts.IUIHintHandler>()
            .OfType<EgxGenesis.StudioHost.StepFieldAccessUIHintHandler>());

        Assert.True(handler.GetSupportsUIHint(StepFieldAccess.Hint));
        Assert.False(handler.GetSupportsUIHint(InputUIHints.DropDown));
        Assert.NotNull(handler.DisplayInputEditor(new Elsa.Studio.Models.DisplayInputEditorContext()));
    }

    private sealed class RoleAccess(IReadOnlyDictionary<Guid, string[]> roles) : IAccess
    {
        public List<Guid> RequestedApplications { get; } = [];

        public Task<IReadOnlyList<string>> ListRoleNamesAsync(Guid applicationId,
            CancellationToken cancellationToken = default)
        {
            RequestedApplications.Add(applicationId);
            return Task.FromResult<IReadOnlyList<string>>(roles[applicationId]);
        }

        public Task<Membership?> GetMembershipAsync(Guid applicationId, Guid actorId,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> CanAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
            string action, string resource, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> CanEndpointAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
            string endpointKey, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public string ScopeFilter(Guid actorId, string entity) => throw new NotImplementedException();
        public Task DefineRoleAsync(Guid applicationId, string roleName,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task GrantRoleToUserAsync(Guid applicationId, string roleName, Guid userId,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task GrantRoleToGroupAsync(Guid applicationId, string roleName, string group,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task GrantPermissionAsync(Guid applicationId, string roleName, string action, string entity,
            string? field = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task GrantMembershipAsync(Guid applicationId, Guid userId, bool creator, bool reviewer,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<EgxGenesis.Persistence.ApplicationTransaction> BeginAsync(Guid applicationId,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task GrantMembershipAsync(EgxGenesis.Persistence.ApplicationTransaction tx, Guid applicationId,
            Guid userId, bool creator, bool reviewer, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task GrantGroupMembershipAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, string groupName, bool creator, bool reviewer,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RevokeGroupMembershipAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, string groupName, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task RemoveMembershipAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, Guid userId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<bool> GrantRoleToUserAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, string roleName, Guid userId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<bool> GrantRoleToGroupAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, string roleName, string group, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<bool> RevokeRoleFromUserAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, string roleName, Guid userId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<bool> RevokeRoleFromGroupAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, string roleName, string group, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<bool> SetRoleCrossPartnerAsync(EgxGenesis.Persistence.ApplicationTransaction tx,
            Guid applicationId, string roleName, bool crossPartner, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<IReadOnlyList<RoleSummary>> ListRolesAsync(Guid applicationId,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<MembershipList> ListMembershipsAsync(Guid applicationId,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> HasRoleAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
            string roleName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<string>> ReadableFieldsAsync(Guid applicationId, string roleName,
            string entity, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}

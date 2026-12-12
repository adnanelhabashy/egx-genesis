using EgxGenesis.Modules.Workflows;
using Elsa.Workflows;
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
    public async Task Input_labels_and_role_dropdown()
    {
        var design = new ServiceCollection();
        design.AddWorkflowDesignHost(PostgresTestSettings.AdminConnectionString, _ => { });
        await using var services = design.BuildServiceProvider();
        var registry = services.GetRequiredService<IActivityRegistry>();
        await registry.RegisterAsync(typeof(HumanTaskActivity));

        var descriptor = registry.Find(typeof(HumanTaskActivity).FullName!);

        Assert.NotNull(descriptor);
        Assert.Equal("Human Task", descriptor.DisplayName);
        Assert.Equal("Waits for a person to accept, return, or reject.", descriptor.Description);
        var inputs = descriptor.Inputs.ToDictionary(input => input.Name);
        Assert.Equal("Task name", inputs[nameof(HumanTaskActivity.TaskName)].DisplayName);
        Assert.Equal("Shown in the Task Inbox.", inputs[nameof(HumanTaskActivity.TaskName)].Description);
        Assert.Equal("Assignee id", inputs[nameof(HumanTaskActivity.AssigneeId)].DisplayName);
        Assert.Equal("A named Assignment: the user id.", inputs[nameof(HumanTaskActivity.AssigneeId)].Description);
        Assert.Equal("Assignment role", inputs[nameof(HumanTaskActivity.AssignmentRole)].DisplayName);
        Assert.Equal("A Task Queue Assignment: the Application Role any holder may claim.",
            inputs[nameof(HumanTaskActivity.AssignmentRole)].Description);
        Assert.Equal("Assignment rule", inputs[nameof(HumanTaskActivity.AssignmentRule)].DisplayName);
        Assert.Equal("'user', 'role', or a resolver such as 'requesters-manager'.",
            inputs[nameof(HumanTaskActivity.AssignmentRule)].Description);
        Assert.Equal("Distinct from", inputs[nameof(HumanTaskActivity.DistinctFrom)].DisplayName);
        Assert.Equal("Comma- or semicolon-separated ids of earlier Human Task steps.",
            inputs[nameof(HumanTaskActivity.DistinctFrom)].Description);
        Assert.Equal("Escalation role", inputs[nameof(HumanTaskActivity.EscalationRole)].DisplayName);
        Assert.Equal("The Application Role that receives the task when nobody is eligible.",
            inputs[nameof(HumanTaskActivity.EscalationRole)].Description);
    }
}

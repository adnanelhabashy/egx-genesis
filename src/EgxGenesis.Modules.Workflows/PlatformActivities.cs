using Elsa.Extensions;
using Elsa.Features.Services;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Records that AddPlatformActivities ran on a host.</summary>
public sealed record PlatformActivitiesRegistered(IReadOnlyList<Type> Activities)
{
    public static PlatformActivitiesRegistered Instance { get; } =
        new([typeof(HumanTaskActivity), typeof(EvaluateRuleActivity), typeof(GetRecordActivity),
            typeof(UpdateRecordActivity)]);
}

public static partial class WorkflowsModuleRegistration
{
    public static void AddPlatformActivities(this IModule elsa)
    {
        elsa.AddActivity<HumanTaskActivity>();
        elsa.AddActivity<EvaluateRuleActivity>();
        elsa.AddActivity<GetRecordActivity>();
        elsa.AddActivity<UpdateRecordActivity>();
        elsa.Services.AddScoped<IPropertyUIHandler, RoleOptionsProvider>();
        elsa.Services.AddSingleton(PlatformActivitiesRegistered.Instance);
    }
}

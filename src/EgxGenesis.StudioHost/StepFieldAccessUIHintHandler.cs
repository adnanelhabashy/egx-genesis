using Elsa.Studio.Contracts;
using Elsa.Studio.Models;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.StudioHost.Components;
using Microsoft.AspNetCore.Components;

namespace EgxGenesis.StudioHost;

public sealed class StepFieldAccessUIHintHandler : IUIHintHandler
{
    public bool GetSupportsUIHint(string uiHint) => uiHint == StepFieldAccess.Hint;

    public string UISyntax => StepFieldAccess.Hint;

    public RenderFragment DisplayInputEditor(DisplayInputEditorContext context) =>
        builder =>
        {
            builder.OpenComponent<CascadingValue<DisplayInputEditorContext>>(0);
            builder.AddAttribute(1, "Value", context);
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
            {
                inner.OpenComponent<StepFieldAccessEditor>(0);
                inner.CloseComponent();
            }));
            builder.CloseComponent();
        };
}

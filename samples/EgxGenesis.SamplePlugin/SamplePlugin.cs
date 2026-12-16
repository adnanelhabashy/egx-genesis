using EgxGenesis.Plugins;

namespace EgxGenesis.SamplePlugin;

public sealed class SamplePlugin : IPlugin
{
    public PluginManifest Manifest => PluginManifestReader.Read(typeof(SamplePlugin).Assembly);

    public void Register(IPluginRegistration registration) =>
        registration.AddActivity(typeof(AuditNoteActivity));
}

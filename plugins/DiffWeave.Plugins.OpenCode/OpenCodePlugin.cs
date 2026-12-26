using DiffWeave.Extensibility;

namespace DiffWeave.Plugins.OpenCode;

/// <summary>Plugin entry point (named in plugin.json): registers one assistant per provider.</summary>
public sealed class OpenCodePlugin : IDiffWeavePlugin
{
    /// <inheritdoc/>
    public void Initialize(IPluginHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        OpenCodeGateway gateway = new(host.Settings);
        host.MergeAssistants.Register(new OpenCodeMergeAssistant(ModelProvider.Ollama, host.Settings, gateway));
        host.MergeAssistants.Register(new OpenCodeMergeAssistant(ModelProvider.Claude, host.Settings, gateway));
    }

    /// <inheritdoc/>
    public void Shutdown()
    {
        // Every run starts and stops its own OpenCode server; nothing outlives a run.
    }
}

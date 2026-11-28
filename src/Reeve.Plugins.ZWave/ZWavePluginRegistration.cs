using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ZWave;

public sealed class ZWavePluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new ZWavePluginFactory()];
}

using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ZWave;

public sealed class ZWavePluginFactory : IPluginFactory
{
    public string PluginTypeId => "zwave";
    public string DisplayName => "Z-Wave (zwave-js)";
    public string Description => "Pair and control Z-Wave devices from Reeve with a USB Z-Wave controller.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField("AdapterInstanceId", "Device id prefix", PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: "default", Description: "Prefix of this network's device ids (<prefix>:<node id>). It does not have to match anything on the adapter. Changing it gives every device a new id. It must not contain a colon."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new ZWavePlugin(instanceId, config, host);
}

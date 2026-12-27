using System.Reflection;

namespace Reeve.Adapters.ZWave.SimulatorTests;

internal static class BuildOutput
{
    public static string AdapterAssembly { get; } = Read(nameof(AdapterAssembly));

    public static string PluginAssembly { get; } = Read(nameof(PluginAssembly));

    public static string ZwaveJsBundle { get; } = Read(nameof(ZwaveJsBundle));

    public static string SimulatedNetwork { get; } = Read(nameof(SimulatedNetwork));

    private static string Read(string key) =>
        typeof(BuildOutput).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(metadata => metadata.Key == key).Value!;
}

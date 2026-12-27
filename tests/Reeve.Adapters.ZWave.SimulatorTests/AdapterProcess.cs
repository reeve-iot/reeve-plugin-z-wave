using System.Net;
using System.Net.Sockets;

namespace Reeve.Adapters.ZWave.SimulatorTests;

internal sealed class AdapterProcess : IAsyncDisposable
{
    private const string ImageVariable = "ZWAVE_ADAPTER_IMAGE";

    private readonly Func<ChildProcess> _start;
    private ChildProcess _process;
    private readonly string? _container;
    private readonly DirectoryInfo _cache;

    private AdapterProcess(Func<ChildProcess> start, string? container, DirectoryInfo cache)
    {
        _start = start;
        _process = start();
        _container = container;
        _cache = cache;
    }

    public IReadOnlyList<string> Output => _process.Output;

    public static AdapterProcess Start(string controllerAddress, Uri gatewayUrl, Guid instanceId, NetworkKeys keys, Action changed)
    {
        var cache = Directory.CreateTempSubdirectory("zwave-adapter-");
        var environment = new Dictionary<string, string>(keys.Variables)
        {
            ["REEVE_GATEWAY_URL"] = gatewayUrl.ToString(),
            ["REEVE_WORKLOAD_TOKEN"] = "simulator-workload-token",
            ["REEVE_INSTANCE_ID"] = instanceId.ToString(),
            ["REEVE_SPEC_HASH"] = "sha256:simulator",
            ["ZWave__SerialPort"] = controllerAddress,
            ["ZWave__ZwaveJsServerPort"] = FreePort().ToString(),
        };

        if (Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } image)
        {
            var container = $"zwave-adapter-{instanceId:N}";
            var variables = environment.Keys.SelectMany(name => new[] { "--env", name });
            return new AdapterProcess(
                () => ChildProcess.Start("docker", ["run", "--rm", "--name", container, "--network", "host", "--volume", $"{container}:/var/lib/zwave-js", .. variables, image], environment, _ => changed()),
                container, cache);
        }

        environment["ZWave__ZwaveJsServerEntryPoint"] = Path.Combine(BuildOutput.ZwaveJsBundle, "node_modules/@zwave-js/server/dist-cjs/bin/server.js");
        environment["ZWave__CacheDirectory"] = cache.FullName;
        environment["ZWave__KeyHashStateFile"] = Path.Combine(cache.FullName, ".key-hash");
        return new AdapterProcess(() => ChildProcess.Start("dotnet", [BuildOutput.AdapterAssembly], environment, _ => changed()), null, cache);
    }

    public async Task StopAsync()
    {
        var (command, arguments) = _container is null
            ? ("kill", new[] { "-TERM", _process.Id.ToString() })
            : ("docker", ["stop", _container]);
        await using var stop = ChildProcess.Start(command, arguments, new Dictionary<string, string>(), _ => { });
        await stop.WaitForExitAsync();
        await _process.WaitForExitAsync();
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        await _process.DisposeAsync();
        _process = _start();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await using var removal = ChildProcess.Start("docker", ["rm", "--force", _container], new Dictionary<string, string>(), _ => { });
            await removal.WaitForExitAsync();
        }
        await _process.DisposeAsync();
        if (_container is not null)
        {
            await using var removal = ChildProcess.Start("docker", ["volume", "rm", "--force", _container], new Dictionary<string, string>(), _ => { });
            await removal.WaitForExitAsync();
        }
        _cache.Delete(recursive: true);
    }
}

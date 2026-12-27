using System.Globalization;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.ZWave;

internal sealed partial class ZwaveJsServerProcess : IZwaveJsServerProcess
{
    private const string NodeExecutable = "node";

    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(2);

    private readonly ZWaveAdapterOptions _options;
    private readonly ILogger<ZwaveJsServerProcess> _logger;
    private readonly TaskCompletionSource<int> _exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Process? _process;
    private volatile string? _failureCause;

    public ZwaveJsServerProcess(
        ZWaveAdapterOptions options,
        ILogger<ZwaveJsServerProcess> logger)
    {
        _options = options;
        _logger = logger;
    }

    public int? Id => _process?.Id;

    public bool IsRunning => _process is { HasExited: false };

    public string? FailureCause => _failureCause;

    public Task<int> ExitedTask => _exitedTcs.Task;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("Process already started.");
        }

        Directory.CreateDirectory(_options.CacheDirectory);
        if (_options.NetworkKeysConfigured)
        {
            File.WriteAllText(SecurityKeysConfigPath(_options), SecurityKeysConfigSource);
        }

        var psi = BuildStartInfo(_options, NodeExecutable);

        _process = new Process { StartInfo = psi };
        _process.OutputDataReceived += (_, e) => ReceiveOutputLine(fromStandardError: false, e.Data);
        _process.ErrorDataReceived += (_, e) => ReceiveOutputLine(fromStandardError: true, e.Data);

        if (!_process.Start())
        {
            throw new InvalidOperationException("Failed to start zwave-js-server subprocess.");
        }

        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        _ = CompleteAfterExitAsync(_process);

        _logger.LogInformation(
            "zwave-js-server subprocess started pid={Pid} port={Port} network_keys_configured={KeysConfigured}",
            _process.Id, _options.ZwaveJsServerPort, _options.NetworkKeysConfigured);

        return Task.CompletedTask;
    }

    private async Task CompleteAfterExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync();
            _exitedTcs.TrySetResult(process.ExitCode);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            _exitedTcs.TrySetResult(-1);
        }
    }

    private void ReceiveOutputLine(bool fromStandardError, string? line)
    {
        if (FailureCauseIn(line) is { } cause) _failureCause = cause;
        ForwardOutputLine(_logger, fromStandardError, line);
    }

    internal static string? FailureCauseIn(string? line) =>
        line is not null && ThrownZwaveError().Match(line) is { Success: true } thrown ? thrown.Groups[1].Value : null;

    [GeneratedRegex(@"^ZWaveError: (.+)$")]
    private static partial Regex ThrownZwaveError();

    internal const string LoopbackHost = "127.0.0.1";

    internal const string SecurityKeysConfigFileName = "zwave-js-server.config.cjs";

    internal const string SecurityKeysConfigSource =
        "module.exports = { securityKeys: { " +
        "S0_Legacy: process.env.S0_LEGACY_KEY, " +
        "S2_Unauthenticated: process.env.S2_UNAUTHENTICATED_KEY, " +
        "S2_Authenticated: process.env.S2_AUTHENTICATED_KEY, " +
        "S2_AccessControl: process.env.S2_ACCESS_CONTROL_KEY } };\n";

    internal static string SecurityKeysConfigPath(ZWaveAdapterOptions options) =>
        Path.Combine(options.CacheDirectory, SecurityKeysConfigFileName);

    internal static ProcessStartInfo BuildStartInfo(ZWaveAdapterOptions options, string nodeExecutable)
    {
        var psi = new ProcessStartInfo
        {
            FileName = nodeExecutable,
            WorkingDirectory = options.CacheDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        RemoveInheritedSecrets(psi.Environment);

        psi.ArgumentList.Add(options.ZwaveJsServerEntryPoint);
        psi.ArgumentList.Add(options.SerialPort);
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(options.ZwaveJsServerPort.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add(LoopbackHost);

        if (options.NetworkKeysConfigured)
        {
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(SecurityKeysConfigPath(options));
            psi.Environment["S0_LEGACY_KEY"] = options.NetworkKeyS0!;
            psi.Environment["S2_UNAUTHENTICATED_KEY"] = options.NetworkKeyS2Unauthenticated!;
            psi.Environment["S2_AUTHENTICATED_KEY"] = options.NetworkKeyS2Authenticated!;
            psi.Environment["S2_ACCESS_CONTROL_KEY"] = options.NetworkKeyS2AccessControl!;
        }

        psi.ArgumentList.Add("--disable-dns-sd");

        return psi;
    }

    internal const string NetworkKeyVariablePrefix = "ZWave__NetworkKey";

    internal static void RemoveInheritedSecrets(IDictionary<string, string?> environment)
    {
        foreach (var name in environment.Keys.Where(IsInheritedSecret).ToList())
        {
            environment.Remove(name);
        }
    }

    private static bool IsInheritedSecret(string name) =>
        string.Equals(name, WorkloadSessionOptions.EnvVars.WorkloadToken, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(NetworkKeyVariablePrefix, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ZWave:NetworkKey", StringComparison.OrdinalIgnoreCase);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_process is null || _process.HasExited)
        {
            return;
        }

        try
        {
            _process.SafeHandle.Signal(PosixSignal.SIGTERM);
            if (await ExitsWithinAsync(_process, GracefulStopTimeout, cancellationToken)) return;

            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }

        await ExitsWithinAsync(_process, KillTimeout, cancellationToken);
    }

    private static async Task<bool> ExitsWithinAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        await process.WaitForExitAsync(deadline.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return process.HasExited;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(CancellationToken.None);
        }
        catch
        {
        }
        _process?.Dispose();
        _process = null;
    }

    internal static void ForwardOutputLine(ILogger logger, bool fromStandardError, string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        logger.Log(OutputLineLevel(fromStandardError, line), "zwave-js-server: {Line}", line);
    }

    internal static LogLevel OutputLineLevel(bool fromStandardError, string line)
    {
        if (line.Contains("[ERROR]", StringComparison.Ordinal)) return LogLevel.Error;
        if (fromStandardError || line.Contains("[WARNING]", StringComparison.Ordinal)) return LogLevel.Warning;
        return LogLevel.Information;
    }
}

internal sealed class DefaultZwaveJsServerProcessFactory : IZwaveJsServerProcessFactory
{
    private readonly IOptions<ZWaveAdapterOptions> _options;
    private readonly ILoggerFactory _loggerFactory;

    public DefaultZwaveJsServerProcessFactory(IOptions<ZWaveAdapterOptions> options, ILoggerFactory loggerFactory)
    {
        _options = options;
        _loggerFactory = loggerFactory;
    }

    public IZwaveJsServerProcess Create() =>
        new ZwaveJsServerProcess(_options.Value, _loggerFactory.CreateLogger<ZwaveJsServerProcess>());
}

internal sealed class TcpZwaveJsServerHealthProbe : IZwaveJsServerHealthProbe
{
    public async Task<bool> IsListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }
}

using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Reeve.Adapters.ZWave;

public interface IZwaveJsHealthSource
{
    bool IsHealthy { get; }

    bool IsCrashLooping { get; }

    string? LastError { get; }

    long RestartCount { get; }

    event Action? Changed;
}

public sealed class ZwaveJsServerSupervisor : IAsyncDisposable, IZwaveJsHealthSource
{
    private readonly ZWaveAdapterOptions _options;
    private readonly IZwaveJsServerProcessFactory _processFactory;
    private readonly IZwaveJsServerHealthProbe _probe;
    private readonly ILogger<ZwaveJsServerSupervisor> _logger;
    private readonly ZWaveMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ConcurrentQueue<DateTimeOffset> _recentCrashes = new();

    private IZwaveJsServerProcess? _current;
    private Task? _loop;
    private CancellationTokenSource? _cts;
    private long _restartCount;
    private volatile bool _isHealthy;
    private volatile string? _lastError;

    public ZwaveJsServerSupervisor(
        IOptions<ZWaveAdapterOptions> options,
        IZwaveJsServerProcessFactory processFactory,
        IZwaveJsServerHealthProbe probe,
        ILogger<ZwaveJsServerSupervisor> logger,
        ZWaveMetrics metrics,
        TimeProvider? timeProvider = null)
    {
        _options = options.Value;
        _processFactory = processFactory;
        _probe = probe;
        _logger = logger;
        _metrics = metrics;
        _time = timeProvider ?? TimeProvider.System;
    }

    public bool IsHealthy => _isHealthy && !IsCrashLooping;

    public bool IsCrashLooping => CrashesInWindow(_time.GetUtcNow()) >= _options.Supervisor.CrashLoopMaxCrashes;

    public string? LastError => _lastError;

    public long RestartCount => Interlocked.Read(ref _restartCount);

    public event Action? Changed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null) return Task.CompletedTask;
        if (_options.NetworkKeyError is { } networkKeyError)
        {
            _lastError = networkKeyError;
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => RunAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
        }
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }
        if (_current is not null)
        {
            try { await _current.StopAsync(cancellationToken); }
            catch { }
            await _current.DisposeAsync();
            _current = null;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _current = _processFactory.Create();
                await _current.StartAsync(ct);
                Interlocked.Increment(ref _restartCount);
                _metrics.SubprocessRestarts.Add(1);

                var ready = await WaitForReadyAsync(ct);
                if (!ready)
                {
                    _logger.LogWarning("zwave-js-server did not begin listening on port {Port} within {Timeout}s",
                        _options.ZwaveJsServerPort, _options.Supervisor.SubprocessReadyTimeoutSeconds);
                    _isHealthy = false;
                    _lastError = await DescribeFailedStartAsync(_current, ct);
                    RecordCrash();
                    Changed?.Invoke();
                    await DisposeCurrentAsync(ct);
                }
                else
                {
                    var readyAt = _time.GetUtcNow();
                    _isHealthy = true;
                    _lastError = null;
                    Changed?.Invoke();
                    var exit = await _current.ExitedTask.WaitAsync(ct);
                    _isHealthy = false;
                    _lastError = DescribeExit(_current, exit);
                    _logger.LogWarning("zwave-js-server subprocess exited code={Exit}", exit);
                    if (_time.GetUtcNow() - readyAt > CrashLoopWindow)
                    {
                        attempt = 0;
                    }
                    RecordCrash();
                    Changed?.Invoke();
                    await DisposeCurrentAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _isHealthy = false;
                _lastError = ex.Message;
                _logger.LogError(ex, "zwave-js-server subprocess crashed");
                RecordCrash();
                Changed?.Invoke();
                await DisposeCurrentAsync(ct);
            }

            if (ct.IsCancellationRequested) break;

            attempt++;
            var delay = ComputeBackoff(attempt);
            _logger.LogInformation("Restarting zwave-js-server in {DelaySeconds:F1}s (attempt {Attempt})",
                delay.TotalSeconds, attempt);

            try { await Task.Delay(delay, _time, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<string> DescribeFailedStartAsync(IZwaveJsServerProcess process, CancellationToken ct) =>
        process.IsRunning
            ? $"zwave-js-server did not start listening within {_options.Supervisor.SubprocessReadyTimeoutSeconds:0.#} s."
            : DescribeExit(process, await process.ExitedTask.WaitAsync(ct));

    private static string DescribeExit(IZwaveJsServerProcess process, int exitCode) =>
        process.FailureCause ?? $"zwave-js-server exited with code {exitCode}. Its output is in the adapter log.";

    private void RecordCrash()
    {
        var now = _time.GetUtcNow();
        _recentCrashes.Enqueue(now);
        while (_recentCrashes.TryPeek(out var head) && now - head > CrashLoopWindow)
        {
            _recentCrashes.TryDequeue(out _);
        }

        var crashes = CrashesInWindow(now);
        if (crashes >= _options.Supervisor.CrashLoopMaxCrashes)
        {
            _logger.LogError("zwave-js-server crash loop detected: {Count} crashes within {WindowSeconds}s",
                crashes, _options.Supervisor.CrashLoopWindowSeconds);
        }
    }

    private TimeSpan CrashLoopWindow => TimeSpan.FromSeconds(_options.Supervisor.CrashLoopWindowSeconds);

    private int CrashesInWindow(DateTimeOffset now) => _recentCrashes.Count(crash => now - crash <= CrashLoopWindow);

    private async Task<bool> WaitForReadyAsync(CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(_options.Supervisor.SubprocessReadyTimeoutSeconds);
        while (!ct.IsCancellationRequested && _time.GetUtcNow() < deadline)
        {
            if (await _probe.IsListeningAsync(_options.ZwaveJsServerPort, TimeSpan.FromSeconds(1), ct))
            {
                return true;
            }
            if (_current?.IsRunning == false) return false;
            try { await Task.Delay(TimeSpan.FromMilliseconds(250), _time, ct); }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }

    private async Task DisposeCurrentAsync(CancellationToken ct)
    {
        if (_current is null) return;
        try { await _current.StopAsync(ct); }
        catch { }
        await _current.DisposeAsync();
        _current = null;
    }

    private TimeSpan ComputeBackoff(int attempt)
    {
        var initial = _options.Supervisor.BackoffInitialSeconds;
        var max = _options.Supervisor.BackoffMaxSeconds;
        var raw = Math.Min(max, initial * Math.Pow(2, Math.Max(0, attempt - 1)));
        var jitter = Random.Shared.NextDouble() * (raw * 0.1);
        return TimeSpan.FromSeconds(raw + jitter);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _cts?.Dispose();
    }
}

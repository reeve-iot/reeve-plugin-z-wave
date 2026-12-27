using Reeve.Adapters.ZWave;

namespace Reeve.Adapters.ZWave.IntegrationTests;

public sealed class FakeZwaveJsServerProcess : IZwaveJsServerProcess
{
    private static int _idSequence = 1000;

    private readonly TaskCompletionSource<int> _exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;
    private bool _stopped;

    public int? Id { get; }
    public bool IsRunning => _started && !_stopped && !_exitedTcs.Task.IsCompleted;
    public string? FailureCause { get; init; }
    public Task<int> ExitedTask => _exitedTcs.Task;

    public FakeZwaveJsServerProcess()
    {
        Id = Interlocked.Increment(ref _idSequence);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _started = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        _exitedTcs.TrySetResult(0);
        return Task.CompletedTask;
    }

    public void SimulateExit(int code = 1)
    {
        _exitedTcs.TrySetResult(code);
    }

    public ValueTask DisposeAsync()
    {
        _exitedTcs.TrySetResult(-1);
        return ValueTask.CompletedTask;
    }
}

public sealed class FakeZwaveJsServerProcessFactory : IZwaveJsServerProcessFactory
{
    private readonly Func<FakeZwaveJsServerProcess> _producer;

    public List<FakeZwaveJsServerProcess> Created { get; } = new();

    public FakeZwaveJsServerProcessFactory(Func<FakeZwaveJsServerProcess> producer)
    {
        _producer = producer;
    }

    public IZwaveJsServerProcess Create()
    {
        var p = _producer();
        Created.Add(p);
        return p;
    }
}

public sealed class FakeZwaveJsServerHealthProbe : IZwaveJsServerHealthProbe
{
    public Func<bool> IsListening { get; set; } = () => true;

    public Task<bool> IsListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken)
        => Task.FromResult(IsListening());
}

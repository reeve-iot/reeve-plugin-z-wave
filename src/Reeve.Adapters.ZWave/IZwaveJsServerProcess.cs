namespace Reeve.Adapters.ZWave;

public interface IZwaveJsServerProcess : IAsyncDisposable
{
    int? Id { get; }

    bool IsRunning { get; }

    string? FailureCause { get; }

    Task<int> ExitedTask { get; }

    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

public interface IZwaveJsServerProcessFactory
{
    IZwaveJsServerProcess Create();
}

public interface IZwaveJsServerHealthProbe
{
    Task<bool> IsListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken);
}

using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class ZwaveJsServerOutputTests
{
    [Theory]
    [InlineData(false, "12:00:00.000 SERVER   driver ready - starting server", LogLevel.Information)]
    [InlineData(false, "12:00:00.000 SERVER   [WARNING] client disconnected", LogLevel.Warning)]
    [InlineData(false, "12:00:00.000 SERVER   [ERROR] failed starting driver.", LogLevel.Error)]
    [InlineData(true, "Error: failed loading config file /var/lib/zwave-js/zwave-js-server.config.cjs", LogLevel.Warning)]
    [InlineData(true, "12:00:00.000 SERVER   [ERROR] error in driver", LogLevel.Error)]
    public void Server_output_reaches_the_container_log_at_a_level_matching_its_severity(
        bool fromStandardError, string line, LogLevel expected)
    {
        var logger = new CapturingLogger();

        ZwaveJsServerProcess.ForwardOutputLine(logger, fromStandardError, line);

        logger.Entries.Should().ContainSingle().Which.Should().Be((expected, $"zwave-js-server: {line}"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_output_lines_are_not_logged(string? line)
    {
        var logger = new CapturingLogger();

        ZwaveJsServerProcess.ForwardOutputLine(logger, fromStandardError: false, line);

        logger.Entries.Should().BeEmpty();
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}

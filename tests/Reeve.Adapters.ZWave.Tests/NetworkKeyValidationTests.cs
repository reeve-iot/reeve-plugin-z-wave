using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class NetworkKeyValidationTests
{
    private const string S0 = "00000000000000000000000000000000";
    private const string S2Unauthenticated = "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF";
    private const string S2Authenticated = "abcdef0123456789abcdef0123456789";
    private const string S2AccessControl = "ABCDEF0123456789ABCDEF012345678A";

    private static ZWaveAdapterOptions Keys(string? s2Authenticated, string? s0 = S0) => new()
    {
        NetworkKeyS0 = s0,
        NetworkKeyS2Unauthenticated = S2Unauthenticated,
        NetworkKeyS2Authenticated = s2Authenticated,
        NetworkKeyS2AccessControl = S2AccessControl,
    };

    [Fact]
    public void Four_different_hexadecimal_keys_are_accepted()
    {
        Keys(S2Authenticated).NetworkKeyError.Should().BeNull();
        Keys(S2Authenticated).NetworkKeysConfigured.Should().BeTrue();
    }

    [Fact]
    public void No_keys_at_all_is_a_valid_setup_without_secure_inclusion()
    {
        var options = new ZWaveAdapterOptions { NetworkKeyS0 = "", NetworkKeyS2Unauthenticated = null };

        options.NetworkKeyError.Should().BeNull();
        options.NetworkKeysConfigured.Should().BeFalse();
    }

    [Theory]
    [InlineData("tooshort")]
    [InlineData("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    [InlineData("abcdef0123456789abcdef0123456789a")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abcdef0123456789ABCDEF012345678a")]
    public void A_refused_key_is_named_and_never_quoted(string? key)
    {
        var options = Keys(key);

        options.NetworkKeysConfigured.Should().BeFalse();
        options.NetworkKeyError.Should().Contain("S2 Authenticated key");
        if (!string.IsNullOrEmpty(key)) options.NetworkKeyError.Should().NotContainEquivalentOf(key);
    }

    [Fact]
    public async Task The_server_is_not_started_with_a_refused_key()
    {
        var factory = Substitute.For<IZwaveJsServerProcessFactory>();
        await using var supervisor = new ZwaveJsServerSupervisor(
            Options.Create(Keys("tooshort")), factory, Substitute.For<IZwaveJsServerHealthProbe>(),
            NullLogger<ZwaveJsServerSupervisor>.Instance, new ZWaveMetrics());

        await supervisor.StartAsync(CancellationToken.None);
        await supervisor.StopAsync(CancellationToken.None);

        factory.DidNotReceive().Create();
        supervisor.IsHealthy.Should().BeFalse();
        supervisor.LastError.Should().Contain("S2 Authenticated key");
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public class NetworkKeyValidationTests
{
    [Theory]
    [InlineData("00000000000000000000000000000000", true)]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF", true)]
    [InlineData("abcdef0123456789abcdef0123456789", true)]
    [InlineData("ABCDEF0123456789ABCDEF0123456789", true)]
    [InlineData("tooshort", false)]
    [InlineData("toolongtooshortandstufftooshort!", false)]
    [InlineData("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ", false)]
    [InlineData("abcdef0123456789abcdef0123456789g", false)]
    [InlineData("", false)]
    public void ZWaveAdapterOptions_KeyValidation(string keyValue, bool shouldBeValid)
    {
        var options = new ZWaveAdapterOptions
        {
            NetworkKeyS0 = keyValue,
            NetworkKeyS2Unauthenticated = keyValue,
            NetworkKeyS2Authenticated = keyValue,
            NetworkKeyS2AccessControl = keyValue
        };

        var isValid = options.NetworkKeysConfigured;

        Assert.Equal(shouldBeValid, isValid);
    }

    [Fact]
    public void ZWaveAdapterOptions_PartialKeysNotConfigured()
    {
        var options = new ZWaveAdapterOptions
        {
            NetworkKeyS0 = "00000000000000000000000000000000",
            NetworkKeyS2Unauthenticated = "11111111111111111111111111111111",
            NetworkKeyS2Authenticated = null,
            NetworkKeyS2AccessControl = null
        };

        var isConfigured = options.NetworkKeysConfigured;

        Assert.False(isConfigured, "All four keys must be present and valid");
    }
}

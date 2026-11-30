using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class WireFormatGoldenTests
{
    [Fact]
    public async Task HealthyResponse_KeepsTheStatusContentTypeAndBodyOfResultsOk()
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;

        await HealthEndpointService.WriteHealthyAsync(context.Response, CancellationToken.None);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().Be("application/json; charset=utf-8");
        Encoding.UTF8.GetString(body.ToArray()).Should().Be("""{"status":"ok"}""");
    }
}

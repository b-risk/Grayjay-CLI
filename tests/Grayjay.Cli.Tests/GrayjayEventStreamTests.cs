using System.Net;
using System.Net.Sockets;
using Grayjay.Cli.Client;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="GrayjayEventStream"/> — the <c>/ws</c> reader the CLI needs because several
/// API endpoints answer lazily (see the README's lazy-results note). Offline coverage here is URL mapping
/// and connection failure; packet delivery against a live server is covered by
/// <see cref="GrayjayHostTests"/>.
/// </summary>
public class GrayjayEventStreamTests
{
    [Theory]
    [InlineData("http://127.0.0.1:1234", "ws://127.0.0.1:1234/ws")]
    [InlineData("https://grayjay.example", "wss://grayjay.example/ws")]
    [InlineData("http://127.0.0.1:1234/", "ws://127.0.0.1:1234/ws")]
    [InlineData("https://grayjay.example/", "wss://grayjay.example/ws")]
    [InlineData("http://127.0.0.1:1234/base", "ws://127.0.0.1:1234/base/ws")]
    public void ToWebSocketUri_MapsSchemeAndAppendsWs(string baseUrl, string expected)
    {
        Assert.Equal(expected, GrayjayEventStream.ToWebSocketUri(baseUrl).ToString());
    }

    [Fact]
    public void ToWebSocketUri_IsCaseInsensitiveAboutHttps()
    {
        Assert.Equal("wss://h/ws", GrayjayEventStream.ToWebSocketUri("HTTPS://h").ToString());
    }

    [Fact]
    public async Task ConnectAsync_WhenNothingListens_Throws()
    {
        var port = UnusedLoopbackPort();

        await Assert.ThrowsAnyAsync<Exception>(() => GrayjayEventStream.ConnectAsync($"http://127.0.0.1:{port}", "token"));
    }

    /// <summary>Bind (and immediately release) a loopback port so a connection to it is refused.</summary>
    private static int UnusedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

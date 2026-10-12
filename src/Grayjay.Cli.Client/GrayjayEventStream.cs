using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Grayjay.Cli.Client;

/// <summary>One packet from Grayjay's <c>/ws</c> endpoint.</summary>
public sealed record GrayjayEvent(string? Id, string? Type, JsonNode? Payload);

/// <summary>
/// Reader for Grayjay's server-push channel (<c>/ws</c>).
///
/// The HTTP API alone is not sufficient: several endpoints are deliberately
/// *lazy*. Multi-plugin searches and the home feed return placeholder rows from
/// <c>Search/SearchLoadLazy</c> / <c>Home/HomeLoadLazy</c> while the plugins are
/// still working, and the fully resolved rows are pushed later as
/// <c>PagerUpdated</c> packets whose <c>id</c> equals the <c>pagerID</c> from the
/// HTTP response (upstream <c>MultiRefreshPager.UpdatePager</c>). The web UI
/// relies on this same channel; so does this CLI.
///
/// The protocol is minimal - clients do not subscribe, the server broadcasts
/// <c>{ id, type, payload }</c> JSON frames to every connection.
/// </summary>
public sealed class GrayjayEventStream : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;

    private GrayjayEventStream(ClientWebSocket socket) => _socket = socket;

    public static Uri ToWebSocketUri(string baseUrl)
    {
        var builder = new UriBuilder(baseUrl);
        builder.Scheme = builder.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        builder.Path = builder.Path.TrimEnd('/') + "/ws";
        return builder.Uri;
    }

    public static async Task<GrayjayEventStream> ConnectAsync(string baseUrl, string? token, CancellationToken cancellationToken = default)
    {
        var socket = new ClientWebSocket();
        if (token is not null)
            socket.Options.SetRequestHeader("_token", token);

        await socket.ConnectAsync(ToWebSocketUri(baseUrl), cancellationToken).ConfigureAwait(false);
        return new GrayjayEventStream(socket);
    }

    public async IAsyncEnumerable<GrayjayEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();

        while (_socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            message.SetLength(0);

            WebSocketReceiveResult receive;
            do
            {
                receive = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                if (receive.MessageType == WebSocketMessageType.Close)
                    yield break;
                message.Write(buffer, 0, receive.Count);
            }
            while (!receive.EndOfMessage);

            var json = Encoding.UTF8.GetString(message.ToArray());

            JsonNode? node = null;
            try
            {
                node = JsonNode.Parse(json);
            }
            catch (System.Text.Json.JsonException)
            {
                // Ignore frames we cannot parse rather than killing the stream.
            }

            yield return new GrayjayEvent(node.Str("id"), node.Str("type"), node.Prop("payload"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Closing a dead socket is not interesting.
        }

        _socket.Dispose();
    }
}

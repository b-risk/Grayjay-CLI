using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Grayjay.Cli.Tests;

/// <summary>A request the test page made, as seen by the test server.</summary>
internal sealed record RecordedRequest(string Path, string Method, string? Cookie, string? UserAgent);

/// <summary>
/// A throwaway HTTP server on a loopback port, so the browser tests can assert what Chromium
/// actually sent (including the <c>Cookie</c> header, which is what plugin login capture
/// depends on) without reaching the real internet.
/// </summary>
internal sealed class TestHttpServer : IAsyncDisposable
{
    private const string LoginPageHtml =
        "<html><body><script>"
        + "document.cookie='fixture_session=abc123; path=/';"
        + "location.href='/done.html';"
        + "</script></body></html>";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public TestHttpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(LoopAsync);
    }

    public int Port { get; }

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public string LoginUrl => BaseUrl + "/login.html";

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();

        try
        {
            await _loop;
        }
        catch
        {
            // shutting down
        }

        _cts.Dispose();
    }

    /// <summary>Waits for the first recorded request matching <paramref name="predicate"/>.</summary>
    public async Task<RecordedRequest?> WaitForAsync(Func<RecordedRequest, bool> predicate, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            foreach (var request in Requests)
            {
                if (predicate(request))
                    return request;
            }

            await Task.Delay(50);
        }

        return null;
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = await ReadHeadAsync(stream);

                var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var requestLine = lines.Length > 0 ? lines[0] : string.Empty;
                var parts = requestLine.Split(' ');
                var method = parts.Length > 0 ? parts[0] : string.Empty;
                var target = parts.Length > 1 ? parts[1] : "/";
                var path = target.Split('?')[0];

                string? cookie = null;
                string? userAgent = null;

                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon < 0)
                        continue;

                    var name = line[..colon];
                    var value = line[(colon + 1)..].Trim();

                    if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                        cookie = value;
                    else if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                        userAgent = value;
                }

                Requests.Enqueue(new RecordedRequest(path, method, cookie, userAgent));

                var body = path switch
                {
                    "/login.html" => LoginPageHtml,
                    "/done.html" => "done",
                    _ => "ok"
                };

                var bytes = Encoding.UTF8.GetBytes(body);
                var header = "HTTP/1.1 200 OK\r\n"
                             + "Content-Type: text/html; charset=utf-8\r\n"
                             + $"Content-Length: {bytes.Length}\r\n"
                             + "Connection: close\r\n\r\n";

                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _cts.Token);
                await stream.WriteAsync(bytes, _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
            catch
            {
                // The browser hangs up between requests; nothing to report.
            }
        }
    }

    private static async Task<string> ReadHeadAsync(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var head = new StringBuilder();

        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read <= 0)
                break;

            head.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (head.ToString().Contains("\r\n\r\n"))
                break;
        }

        return head.ToString();
    }
}

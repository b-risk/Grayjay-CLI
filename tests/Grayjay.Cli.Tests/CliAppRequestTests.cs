using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// Request-shape tests against a stub Grayjay HTTP API: they prove exactly what the CLI puts on
/// the wire (paths, query parameters, pagination calls) without booting the engine, so they can
/// assert things a live server cannot show directly (for example that <c>--page-size</c> reaches
/// <c>HomeLoadLazy</c>, and that <c>--all</c> walks the next-page endpoint exactly once).
///
/// The stub answers <c>/ws</c> with plain HTTP; the CLI tolerates a missing event channel, which
/// is exactly the behavior these tests rely on (<c>--wait 0</c> plus a null event stream).
/// </summary>
public class CliAppRequestTests
{
    // ---------------------------------------------------------------- stub server

    private sealed record RecordedCall(string Method, string Target, string? Body);

    private sealed class StubApi : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly ConcurrentDictionary<string, string> _responses = new();
        private readonly ConcurrentDictionary<string, Func<string>> _dynamic = new();
        private readonly ConcurrentDictionary<string, int> _statuses = new();

        public StubApi()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(LoopAsync);
        }

        public int Port { get; }

        public string BaseUrl => $"http://127.0.0.1:{Port}";

        public ConcurrentQueue<RecordedCall> Calls { get; } = new();

        /// <summary>Registers a JSON response for a method+path (query string is ignored for lookup).</summary>
        public void Respond(string method, string path, string json) => _responses[$"{method} {path}"] = json;

        /// <summary>Registers a response with a non-200 status, for upstream's guards.</summary>
        public void RespondWithStatus(string method, string path, int status, string json)
        {
            _responses[$"{method} {path}"] = json;
            _statuses[$"{method} {path}"] = status;
        }

        /// <summary>
        /// Registers a response computed per request, for state that changes between calls (for
        /// example upstream only reporting a stored login once the flow has finished).
        /// </summary>
        public void RespondWith(string method, string path, Func<string> json) => _dynamic[$"{method} {path}"] = json;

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
                    var (head, body) = await ReadRequestAsync(stream);

                    var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    var parts = lines[0].Split(' ');
                    var method = parts[0];
                    var target = parts.Length > 1 ? parts[1] : "/";
                    var path = target.Split('?')[0];

                    Calls.Enqueue(new RecordedCall(method, target, body));

                    string? json = null;
                    if (_dynamic.TryGetValue($"{method} {path}", out var next))
                        json = next();
                    else
                        _responses.TryGetValue($"{method} {path}", out json);

                    string status;
                    if (json is null)
                        status = "404 Not Found";
                    else if (_statuses.TryGetValue($"{method} {path}", out var code))
                        status = $"{code} {ReasonPhrase(code)}";
                    else
                        status = "200 OK";

                    var payload = json ?? string.Empty;
                    var bytes = Encoding.UTF8.GetBytes(payload);
                    var header = $"HTTP/1.1 {status}\r\n"
                                 + "Content-Type: application/json; charset=utf-8\r\n"
                                 + $"Content-Length: {bytes.Length}\r\n"
                                 + "Connection: close\r\n\r\n";

                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _cts.Token);
                    await stream.WriteAsync(bytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch
                {
                    // the client hangs up; nothing to report
                }
            }
        }

        private static string ReasonPhrase(int code) => code switch
        {
            400 => "Bad Request",
            404 => "Not Found",
            500 => "Internal Server Error",
            _ => "Status"
        };

        private static async Task<(string Head, string Body)> ReadRequestAsync(NetworkStream stream)
        {
            var buffer = new List<byte>(8192);
            var chunk = new byte[8192];
            var headerEnd = -1;
            var contentLength = 0;

            while (true)
            {
                if (headerEnd < 0)
                {
                    headerEnd = IndexOfHeaderEnd(buffer);
                    if (headerEnd >= 0)
                        contentLength = ParseContentLength(Encoding.ASCII.GetString(buffer.ToArray(), 0, headerEnd));
                }

                if (headerEnd >= 0 && buffer.Count - (headerEnd + 4) >= contentLength)
                    break;

                var read = await stream.ReadAsync(chunk);
                if (read <= 0)
                    break;

                buffer.AddRange(chunk.Take(read));
            }

            var headText = headerEnd >= 0
                ? Encoding.ASCII.GetString(buffer.ToArray(), 0, headerEnd)
                : Encoding.ASCII.GetString(buffer.ToArray());

            var bodyText = headerEnd >= 0
                ? Encoding.UTF8.GetString(buffer.ToArray(), headerEnd + 4, Math.Min(contentLength, buffer.Count - (headerEnd + 4)))
                : string.Empty;

            return (headText, bodyText);
        }

        private static int IndexOfHeaderEnd(List<byte> buffer)
        {
            for (var i = 0; i + 3 < buffer.Count; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                    return i;
            }

            return -1;
        }

        private static int ParseContentLength(string head)
        {
            foreach (var line in head.Split("\r\n"))
            {
                var colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    return int.TryParse(line[(colon + 1)..].Trim(), out var length) ? length : 0;
            }

            return 0;
        }
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<(int Code, string Stdout, string Stderr)> Run(StubApi api, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await CliApp.RunAsync(
            args.Concat(new[] { "--base-url", api.BaseUrl, "--token", "test-token" }).ToArray(),
            stdout,
            stderr);

        return (code, stdout.ToString(), stderr.ToString());
    }

    private static JsonArray ParseArray(string stdout)
    {
        var node = JsonNode.Parse(stdout);
        return Assert.IsType<JsonArray>(node);
    }

    private static string? QueryValue(string target, string name)
    {
        var query = target.Split('?').Skip(1).FirstOrDefault();
        if (query is null)
            return null;

        foreach (var pair in query.Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0] == name)
                return Uri.UnescapeDataString(parts[1]);
        }

        return null;
    }

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task Home_All_WalksNextPage_AndSendsPageSize()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Home/HomeLoadLazy",
            """{"pagerID":"home-1","results":[{"url":"https://example.test/v1","name":"One"}],"hasMore":true}""");
        api.Respond("GET", "/Home/HomeNextPage",
            """{"pagerID":"home-1","results":[{"url":"https://example.test/v2","name":"Two"}],"hasMore":false}""");

        var (code, stdout, stderr) = await Run(api, "home", "--all", "--json", "--page-size", "7", "--wait", "0");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        var array = ParseArray(stdout);
        Assert.Equal(2, array.Count);
        Assert.Equal("https://example.test/v1", ((JsonObject)array[0]!)["url"]!.GetValue<string>());
        Assert.Equal("https://example.test/v2", ((JsonObject)array[1]!)["url"]!.GetValue<string>());

        var calls = api.Calls.ToArray();
        Assert.Contains(calls, c => c.Method == "GET" && c.Target == "/Home/HomeLoadLazy?initialPageSize=7");
        Assert.Single(calls, c => c.Method == "GET" && c.Target == "/Home/HomeNextPage");
    }

    [Fact]
    public async Task Home_WithoutAll_DoesNotRequestTheNextPage()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Home/HomeLoadLazy",
            """{"pagerID":"home-1","results":[{"url":"https://example.test/v1","name":"One"}],"hasMore":true}""");
        api.Respond("GET", "/Home/HomeNextPage", """{"pagerID":"home-1","results":[],"hasMore":false}""");

        var (code, stdout, _) = await Run(api, "home", "--json", "--wait", "0");

        Assert.Equal(0, code);
        Assert.NotNull(JsonNode.Parse(stdout));

        Assert.DoesNotContain(api.Calls, c => c.Target == "/Home/HomeNextPage");
    }

    [Fact]
    public async Task Search_All_WalksNextPage_AndSendsTheQuery()
    {
        await using var api = new StubApi();
        api.Respond("POST", "/Search/SearchLoadLazy",
            """{"pagerID":"s-1","results":[{"url":"https://example.test/a","name":"A"}],"hasMore":true}""");
        api.Respond("GET", "/Search/SearchNextPage",
            """{"pagerID":"s-1","results":[{"url":"https://example.test/b","name":"B"}],"hasMore":false}""");

        var (code, stdout, stderr) = await Run(api, "search", "hello", "world", "--all", "--json", "--wait", "0");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        var array = ParseArray(stdout);
        Assert.Equal(2, array.Count);
        Assert.Equal("https://example.test/a", ((JsonObject)array[0]!)["url"]!.GetValue<string>());
        Assert.Equal("https://example.test/b", ((JsonObject)array[1]!)["url"]!.GetValue<string>());

        var search = Assert.Single(api.Calls, c => c.Method == "POST" && c.Target == "/Search/SearchLoadLazy");
        var body = Assert.IsType<JsonObject>(JsonNode.Parse(search.Body!));
        Assert.Equal("hello world", body["query"]!.GetValue<string>());
        Assert.Equal(1, body["type"]!.GetValue<int>());

        Assert.Single(api.Calls, c => c.Method == "GET" && c.Target == "/Search/SearchNextPage");
    }

    [Fact]
    public async Task Search_WithoutAll_DoesNotRequestTheNextPage()
    {
        await using var api = new StubApi();
        api.Respond("POST", "/Search/SearchLoadLazy",
            """{"pagerID":"s-1","results":[{"url":"https://example.test/a","name":"A"}],"hasMore":true}""");
        api.Respond("GET", "/Search/SearchNextPage", """{"pagerID":"s-1","results":[],"hasMore":false}""");

        var (code, _, _) = await Run(api, "search", "hello", "--json", "--wait", "0");

        Assert.Equal(0, code);
        Assert.DoesNotContain(api.Calls, c => c.Target == "/Search/SearchNextPage");
    }

    [Fact]
    public async Task PluginsInstall_EnablesTheNewPluginByDefault()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Sources/SourceInstall", """{"id":"plugin-1","name":"Test"}""");
        api.Respond("GET", "/Sources/SourceEnable", "true");

        var (code, stdout, stderr) = await Run(api, "plugins", "install", "https://plugins.example.test/test.json");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Contains(api.Calls, c => c.Method == "GET" && c.Target.StartsWith("/Sources/SourceInstall?url="));
        Assert.Contains(api.Calls, c => c.Method == "GET" && c.Target == "/Sources/SourceEnable?id=plugin-1");
    }

    [Fact]
    public async Task PluginsInstall_NoEnable_SkipsTheEnableCall()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Sources/SourceInstall", """{"id":"plugin-1","name":"Test"}""");
        api.Respond("GET", "/Sources/SourceEnable", "true");

        var (code, _, _) = await Run(api, "plugins", "install", "https://plugins.example.test/test.json", "--no-enable");

        Assert.Equal(0, code);
        Assert.DoesNotContain(api.Calls, c => c.Target.StartsWith("/Sources/SourceEnable"));
    }

    [Fact]
    public async Task Login_WaitsForTheStoredAuth_ThenReportsUpstreamsAnswer()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Sources/SourceLogin", "true");

        var stateChecks = 0;
        api.RespondWith("GET", "/Sources/SourceStates", () =>
        {
            // Upstream only reports the login once the flow's window-close handler stored it.
            var loggedIn = Interlocked.Increment(ref stateChecks) >= 3;
            return $$"""[{"config":{"id":"plugin-1"},"hasLoggedIn":{{(loggedIn ? "true" : "false")}}}]""";
        });

        var (code, stdout, stderr) = await Run(api, "login", "plugin-1", "--wait", "5000");

        Assert.Equal(0, code);
        Assert.Contains("true", stdout);
        Assert.Empty(stderr);

        var calls = api.Calls.ToArray();
        Assert.Contains(calls, c => c.Method == "GET" && c.Target == "/Sources/SourceLogin?id=plugin-1");
        Assert.True(calls.Count(c => c.Target.StartsWith("/Sources/SourceStates")) >= 3,
            "the CLI must keep checking until the auth is reported stored");
    }

    [Fact]
    public async Task Login_WithoutAStoredAuth_FailsInsteadOfClaimingSuccess()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Sources/SourceLogin", "true");
        api.Respond("GET", "/Sources/SourceStates", """[{"config":{"id":"plugin-1"},"hasLoggedIn":false}]""");

        var (code, stdout, stderr) = await Run(api, "login", "plugin-1", "--wait", "400");

        Assert.Equal(1, code);
        Assert.Contains("false", stdout);
        Assert.Contains("no auth was stored", stderr);
    }

    [Fact]
    public async Task Api_Compact_EmitsOneUnbrokenLine()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Sources/SourceStates", "{\n  \"sources\": [\n  ]\n}");

        var (code, stdout, stderr) = await Run(api, "api", "GET", "Sources/SourceStates", "--compact");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        var line = stdout.TrimEnd('\n', '\r');
        Assert.DoesNotContain('\n', line);
        Assert.NotNull(JsonNode.Parse(line));
    }

    [Fact]
    public async Task Api_Default_KeepsTheServerPayload()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Videos/Video", """{"id":"v1","name":"Hello"}""");

        var (code, stdout, _) = await Run(api, "api", "GET", "Videos/Video");

        Assert.Equal(0, code);
        var node = Assert.IsType<JsonObject>(JsonNode.Parse(stdout));
        Assert.Equal("v1", node["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Play_AsksForASourceWithoutEchoingTheRawUrl()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Details/VideoLoad", """{"url":"https://odysee.com/@someone:1/a-video:2"}""");
        api.Respond("GET", "/Details/SourceAuto", """{"url":"/details/SourceHLS?tag=abc","type":1}""");
        api.Respond("GET", "/Details/VideoClose", "{}");

        var (code, _, stderr) = await Run(api, "play", "https://odysee.com/@Someone:1/a-video:0");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        // The video is loaded by the url the user typed, but Details/SourceAuto must not receive it:
        // upstream compares that url against the loaded video's canonical Url and rejects any
        // difference, which is what plugins that normalise their urls produce.
        Assert.Single(api.Calls, c => c.Method == "GET" && c.Target.StartsWith("/Details/VideoLoad", StringComparison.Ordinal));

        var source = Assert.Single(api.Calls, c => c.Method == "GET" && c.Target.StartsWith("/Details/SourceAuto", StringComparison.Ordinal));
        Assert.DoesNotContain("url=", source.Target);
    }

    [Fact]
    public async Task Post_LoadsThePostByUrl()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Details/PostLoad", """{"post":{"url":"https://example.test/p1","name":"A post"}}""");

        var (code, stdout, stderr) = await Run(api, "post", "https://example.test/p1", "--json");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.NotNull(JsonNode.Parse(stdout));

        var call = Assert.Single(api.Calls, c => c.Method == "GET" && c.Target.StartsWith("/Details/PostLoad", StringComparison.Ordinal));
        Assert.Equal("/Details/PostLoad?url=" + Uri.EscapeDataString("https://example.test/p1"), call.Target);
    }

    [Fact]
    public async Task Post_TextOutput_RendersTheBodyAsText()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Details/PostLoad",
            """{"post":{"url":"https://example.test/p1","name":"A post","author":{"name":"Someone"},"content":"<p>Hello <b>world</b> &amp; friends</p><p>Second line</p>"}}""");

        var (code, stdout, stderr) = await Run(api, "post", "https://example.test/p1");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        Assert.Contains("A post", stdout);
        Assert.Contains("by Someone", stdout);
        Assert.Contains("Hello world & friends", stdout);
        Assert.DoesNotContain("<p>", stdout);
    }

    [Fact]
    public async Task Channel_WithoutContent_OnlyLoadsTheChannel()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Channel/Channel", """{"url":"https://example.test/c","name":"A channel"}""");

        var (code, stdout, stderr) = await Run(api, "channel", "https://example.test/c", "--json");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.NotNull(JsonNode.Parse(stdout));

        Assert.Single(api.Calls, c => c.Target.StartsWith("/Channel/Channel?url=", StringComparison.Ordinal));
        Assert.DoesNotContain(api.Calls, c => c.Target.StartsWith("/Channel/ChannelContentLoad", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Channel_WithContent_WalksTheContentPager()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Channel/ChannelContentLoad",
            """{"results":[{"url":"https://example.test/v1","name":"One","contentType":1},{"url":"https://example.test/p1","name":"Two","contentType":2}],"hasMore":true}""");
        api.Respond("GET", "/Channel/ChannelContentNextPage",
            """{"results":[{"url":"https://example.test/v2","name":"Three","contentType":1}],"hasMore":false}""");

        var (code, stdout, stderr) = await Run(api, "channel", "https://example.test/c", "--content", "--all", "--json");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        var array = ParseArray(stdout);
        Assert.Equal(3, array.Count);
        Assert.Equal("https://example.test/v2", ((JsonObject)array[2]!)["url"]!.GetValue<string>());

        // --content is the channel pager: it takes the url itself, so the metadata call would be
        // a second round trip for nothing.
        Assert.Single(api.Calls, c => c.Target == "/Channel/ChannelContentLoad?url=" + Uri.EscapeDataString("https://example.test/c"));
        Assert.Single(api.Calls, c => c.Target == "/Channel/ChannelContentNextPage");
        Assert.DoesNotContain(api.Calls, c => c.Target.StartsWith("/Channel/Channel?url=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Channel_Content_TextOutput_SaysWhatEachRowIs()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Channel/ChannelContentLoad",
            """{"results":[{"url":"https://example.test/v1","name":"One","contentType":1},{"url":"https://example.test/p1","name":"Two","contentType":2},{"url":"https://example.test/l1","name":"Three","isLive":true},{"url":"https://example.test/p2","name":"Four","textType":1,"content":"<p>hi</p>"},{"url":"https://example.test/v2","name":"Five","duration":90}],"hasMore":false}""");

        var (code, stdout, stderr) = await Run(api, "channel", "https://example.test/c", "--content");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        Assert.Contains("[video] One", stdout);
        Assert.Contains("[post] Two", stdout);
        Assert.Contains("[live] Three", stdout);
        // Without contentType from the plugin, the post-only and video-only fields still tell
        // the two apart.
        Assert.Contains("[post] Four", stdout);
        Assert.Contains("[video] Five", stdout);
    }

    // ---------------------------------------------------------------- downloads

    private const string DownloadSourcesWithAudio =
        """{"ID":"src-1","VideoSources":[{"name":"1080p","width":1920}],"AudioSources":[{"name":"audio","bitrate":128}],"SubtitleSources":[],"ManifestSources":{}}""";

    [Fact]
    public async Task Download_LoadsSourcesThenStartsWithTheBestDefaults()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download",
            """{"State":"QUEUED","Video":{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo"}}""");

        var (code, stdout, stderr) = await Run(api, "download", "https://example.test/v1", "--detach");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Contains("Me at the zoo", stdout);

        var sources = Assert.Single(api.Calls, c => c.Target.StartsWith("/Download/LoadDownloadSources", StringComparison.Ordinal));
        Assert.Equal("https://example.test/v1", QueryValue(sources.Target, "url"));

        // The source lists arrive best-first, so the defaults are the first entry of each; the
        // started download has to carry the id from the sources call or upstream rejects it.
        var start = Assert.Single(api.Calls, c => c.Target.StartsWith("/Download/Download?", StringComparison.Ordinal));
        Assert.Equal("src-1", QueryValue(start.Target, "id"));
        Assert.Equal("0", QueryValue(start.Target, "videoIndex"));
        Assert.Equal("0", QueryValue(start.Target, "audioIndex"));
        Assert.Equal("-1", QueryValue(start.Target, "subtitleIndex"));
        Assert.Equal("-1", QueryValue(start.Target, "manifestIndex"));
    }

    [Fact]
    public async Task Download_WithoutAudioSources_SendsNoAudioIndex()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources",
            """{"ID":"src-2","VideoSources":[{"name":"720p"}],"AudioSources":[],"SubtitleSources":[],"ManifestSources":{}}""");
        api.Respond("GET", "/Download/Download", """{"State":"QUEUED","Video":{"ID":{"Value":"abc"},"Name":"A video"}}""");

        var (code, _, stderr) = await Run(api, "download", "https://example.test/v1", "--detach");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        var start = Assert.Single(api.Calls, c => c.Target.StartsWith("/Download/Download?", StringComparison.Ordinal));
        Assert.Equal("-1", QueryValue(start.Target, "audioIndex"));
    }

    [Fact]
    public async Task Download_ExplicitIndexes_ReachTheRequestUnchanged()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download", """{"State":"QUEUED","Video":{"ID":{"Value":"abc"},"Name":"A video"}}""");

        var (code, _, stderr) = await Run(api, "download", "https://example.test/v1",
            "--video", "2", "--audio", "1", "--subtitle", "0", "--detach");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        var start = Assert.Single(api.Calls, c => c.Target.StartsWith("/Download/Download?", StringComparison.Ordinal));
        Assert.Equal("2", QueryValue(start.Target, "videoIndex"));
        Assert.Equal("1", QueryValue(start.Target, "audioIndex"));
        Assert.Equal("0", QueryValue(start.Target, "subtitleIndex"));
    }

    [Fact]
    public async Task Download_ManifestSource_SendsAVariantIndex()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources",
            """{"ID":"src-3","VideoSources":[{"name":"HLS","type":"HLSManifestSource"}],"AudioSources":[],"SubtitleSources":[],"ManifestSources":{"0":[{"name":"1080p"},{"name":"720p"}]}}""");
        api.Respond("GET", "/Download/Download", """{"State":"QUEUED","Video":{"ID":{"Value":"abc"},"Name":"A stream"}}""");

        var (code, _, stderr) = await Run(api, "download", "https://example.test/stream", "--detach");

        Assert.Equal(0, code);
        Assert.Empty(stderr);

        // A manifest source is downloaded by variant, and upstream rejects a negative index then.
        var start = Assert.Single(api.Calls, c => c.Target.StartsWith("/Download/Download?", StringComparison.Ordinal));
        Assert.Equal("0", QueryValue(start.Target, "manifestIndex"));
    }

    [Fact]
    public async Task Download_ManifestOverride_ReachesTheRequestUnchanged()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources",
            """{"ID":"src-3","VideoSources":[{"name":"HLS","type":"HLSManifestSource"}],"AudioSources":[],"SubtitleSources":[],"ManifestSources":{"0":[{"name":"1080p"},{"name":"720p"}]}}""");
        api.Respond("GET", "/Download/Download", """{"State":"QUEUED","Video":{"ID":{"Value":"abc"},"Name":"A stream"}}""");

        var (code, _, _) = await Run(api, "download", "https://example.test/stream", "--manifest", "1", "--detach");

        Assert.Equal(0, code);
        var start = Assert.Single(api.Calls, c => c.Target.StartsWith("/Download/Download?", StringComparison.Ordinal));
        Assert.Equal("1", QueryValue(start.Target, "manifestIndex"));
    }

    [Fact]
    public async Task Download_WithoutUrl_PrintsUsage()
    {
        await using var api = new StubApi();

        var (code, _, stderr) = await Run(api, "download");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli download <url>", stderr);
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task Download_NonNumericIndex_PrintsUsageInsteadOfGuessing()
    {
        await using var api = new StubApi();

        var (code, _, stderr) = await Run(api, "download", "https://example.test/v1", "--video", "best");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli download <url>", stderr);
        Assert.DoesNotContain(api.Calls, c => c.Target.StartsWith("/Download/LoadDownloadSources", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Download_WaitsAndReportsTheFinishedFile()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download",
            """{"State":"QUEUED","Video":{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo"}}""");

        // The transfer reports progress once and is then gone from the in-progress list.
        var polls = 0;
        api.RespondWith("GET", "/Download/GetDownloading", () =>
            Interlocked.Increment(ref polls) == 1
                ? """[{"State":3,"Progress":0.5,"Video":{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo"}}]"""
                : "[]");

        api.Respond("GET", "/Download/GetDownloaded",
            """[{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo","VideoSources":[{"FilePath":"/tmp/videos/me-at-the-zoo.mp4"}]}]""");

        var (code, stdout, stderr) = await Run(api, "download", "https://example.test/v1", "--wait", "5000");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        // Upstream reports the state as a number; the command has to make it readable.
        Assert.Contains("50%, DOWNLOADING", stdout);
        Assert.Contains("Me at the zoo: downloaded", stdout);
        Assert.Contains("/tmp/videos/me-at-the-zoo.mp4", stdout);
    }

    [Fact]
    public async Task Download_Json_KeepsStdoutMachineReadable()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download",
            """{"State":1,"Video":{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo"}}""");
        api.Respond("GET", "/Download/GetDownloading",
            """[{"State":3,"Progress":0.42,"Video":{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo"}}]""");
        api.Respond("GET", "/Download/GetDownloaded",
            """[{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo","VideoSources":[{"FilePath":"/tmp/videos/me-at-the-zoo.mp4"}]}]""");

        var (code, stdout, _) = await Run(api, "download", "https://example.test/v1", "--json", "--wait", "1500");

        Assert.Equal(0, code);
        // Parsing throws if a progress line leaked into stdout.
        var node = Assert.IsType<JsonObject>(JsonNode.Parse(stdout));
        Assert.Equal("Me at the zoo", node["Name"]?.GetValue<string>() ?? node["name"]?.GetValue<string>());
    }

    [Fact]
    public async Task Download_IgnoresAStaleEntryFromAnotherPlugin()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download",
            """{"State":1,"Video":{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo"}}""");
        // Another plugin's leftover entry for the same value, already failed. Its error is not ours.
        api.Respond("GET", "/Download/GetDownloading",
            """[{"State":7,"Error":"relay refused","Video":{"ID":{"PluginID":"other","Value":"abc"},"Name":"Me at the zoo"}}]""");
        api.Respond("GET", "/Download/GetDownloaded",
            """[{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo","VideoSources":[{"FilePath":"/tmp/videos/me-at-the-zoo.mp4"}]}]""");

        var (code, stdout, stderr) = await Run(api, "download", "https://example.test/v1", "--wait", "3000");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.DoesNotContain("relay refused", stdout + stderr);
        Assert.Contains("Me at the zoo: downloaded", stdout);
    }

    [Fact]
    public async Task Download_WaitsForTheEntryToBeFinalized()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download",
            """{"State":1,"Video":{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo"}}""");
        // Upstream drops the entry from the in-progress list while it is still validating, so the
        // finished entry can appear a moment later.
        api.Respond("GET", "/Download/GetDownloading", "[]");

        var checks = 0;
        api.RespondWith("GET", "/Download/GetDownloaded", () =>
            Interlocked.Increment(ref checks) < 3
                ? "[]"
                : """[{"ID":{"PluginID":"p1","Value":"abc"},"Name":"Me at the zoo","VideoSources":[{"FilePath":"/tmp/videos/me-at-the-zoo.mp4"}]}]""");

        var (code, stdout, stderr) = await Run(api, "download", "https://example.test/v1", "--wait", "2000");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Contains("Me at the zoo: downloaded", stdout);
        Assert.True(checks >= 3, "the CLI must keep checking for the finalized entry");
    }

    [Fact]
    public async Task Download_ThatNeverFinishes_ReportsFailure()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download",
            """{"State":"QUEUED","Video":{"ID":{"Value":"abc"},"Name":"Me at the zoo"}}""");
        api.Respond("GET", "/Download/GetDownloading",
            """[{"State":"ERROR","Progress":0.1,"Error":"cdn refused the transfer","Video":{"ID":{"Value":"abc"},"Name":"Me at the zoo"}}]""");
        api.Respond("GET", "/Download/GetDownloaded", "[]");

        var (code, _, stderr) = await Run(api, "download", "https://example.test/v1", "--wait", "1500");

        Assert.Equal(3, code);
        Assert.Contains("cdn refused the transfer", stderr);
        Assert.Contains("did not complete", stderr);
    }

    [Fact]
    public async Task Download_FindsTheFinishedEntryInTheShapeUpstreamActuallyReturns()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.Respond("GET", "/Download/Download",
            """{"state":1,"video":{"id":{"pluginID":"p1","value":"abc"},"name":"Me at the zoo"}}""");
        api.Respond("GET", "/Download/GetDownloading", "[]");
        // The shape upstream really returns: camelCase, the id at the top level, and an entry-level
        // "video" that holds the sources and has no id of its own.
        api.Respond("GET", "/Download/GetDownloaded",
            """[{"id":{"platform":"YouTube","value":"abc","pluginID":"p1"},"name":"Me at the zoo","video":{"videoSources":[{"type":"LocalVideoSource","filePath":"/tmp/videos/me-at-the-zoo.mp4"}]},"videoSources":[{"type":"LocalVideoSource","filePath":"/tmp/videos/me-at-the-zoo.mp4"}],"audioSources":[{"type":"LocalAudioSource","filePath":"/tmp/videos/me-at-the-zoo.mp4a"}]}]""");

        var (code, stdout, stderr) = await Run(api, "download", "https://example.test/v1", "--wait", "2000");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Contains("Me at the zoo: downloaded", stdout);
        Assert.Contains("/tmp/videos/me-at-the-zoo.mp4", stdout);
        // A separate audio track has to be reported too; it is a file that landed.
        Assert.Contains("/tmp/videos/me-at-the-zoo.mp4a", stdout);
    }

    [Fact]
    public async Task Download_AlreadyInProgress_ReportsThatInsteadOfFailing()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/LoadDownloadSources", DownloadSourcesWithAudio);
        api.RespondWithStatus("GET", "/Download/Download", 400, "Already downloaded");

        var (code, stdout, stderr) = await Run(api, "download", "https://example.test/v1");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Contains("already downloading", stdout);
    }

    [Fact]
    public async Task DownloadsActive_AsksForTheDownloadingList()
    {
        await using var api = new StubApi();
        api.Respond("GET", "/Download/GetDownloading", """[{"State":"DOWNLOADING","Progress":0.25}]""");

        var (code, stdout, stderr) = await Run(api, "downloads", "active", "--json");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Single(ParseArray(stdout));
        Assert.Single(api.Calls, c => c.Target == "/Download/GetDownloading");
    }
}
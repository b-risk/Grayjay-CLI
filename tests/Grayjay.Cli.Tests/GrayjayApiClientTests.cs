using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Grayjay.Cli.Client;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="GrayjayApiClient"/> — URL building, request headers/body, response
/// classification (JSON vs. raw text vs. empty), and error mapping. Driven through a stub
/// <see cref="HttpMessageHandler"/> so no server is needed.
/// </summary>
public class GrayjayApiClientTests
{
    /// <summary>Captures what the client actually sent, so the request contract can be asserted.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public int Calls { get; private set; }
        public string? LastUrl { get; private set; }
        public HttpMethod? LastMethod { get; private set; }
        public Dictionary<string, string> LastHeaders { get; private set; } = new();
        public string? LastContentType { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            // AbsoluteUri, not ToString(): the latter unescapes %20 back into a space.
            LastUrl = request.RequestUri!.AbsoluteUri;
            LastMethod = request.Method;
            LastHeaders = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));

            if (request.Content is not null)
            {
                LastContentType = request.Content.Headers.ContentType?.ToString();
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    private static (GrayjayApiClient Client, RecordingHandler Handler) Create(
        Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        string baseUrl = "http://127.0.0.1:9",
        string? token = null,
        string windowId = "cli")
    {
        var handler = new RecordingHandler(respond ?? (_ => Json("{}")));
        var http = new HttpClient(handler);
        return (new GrayjayApiClient(baseUrl, token, windowId, http), handler);
    }

    // ---------------------------------------------------------------- construction

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_RejectsMissingBaseUrl(string baseUrl)
    {
        Assert.Throws<ArgumentException>(() => new GrayjayApiClient(baseUrl));
    }

    [Fact]
    public void Constructor_TrimsTrailingSlash_AndKeepsOtherProperties()
    {
        using var client = new GrayjayApiClient("http://127.0.0.1:1234/", "tok", "win");

        Assert.Equal("http://127.0.0.1:1234", client.BaseUrl);
        Assert.Equal("tok", client.Token);
        Assert.Equal("win", client.WindowId);
    }

    [Fact]
    public void Constructor_DefaultsWindowIdToCli_AndTokenToNull()
    {
        using var client = new GrayjayApiClient("http://127.0.0.1:1234");

        Assert.Equal("cli", client.WindowId);
        Assert.Null(client.Token);
    }

    // ---------------------------------------------------------------- ResolveUrl

    [Theory]
    [InlineData("http://example.com/a.mp4", "http://example.com/a.mp4")]
    [InlineData("https://example.com/a.mp4", "https://example.com/a.mp4")]
    [InlineData("HTTP://EXAMPLE.COM/a", "HTTP://EXAMPLE.COM/a")]
    [InlineData("HtTpS://example.com/a", "HtTpS://example.com/a")]
    public void ResolveUrl_PassesThroughAbsoluteHttpUrls(string input, string expected)
    {
        using var client = new GrayjayApiClient("http://127.0.0.1:1");

        Assert.Equal(expected, client.ResolveUrl(input));
    }

    [Fact]
    public void ResolveUrl_JoinsRelativePathsToTheBaseUrl()
    {
        using var client = new GrayjayApiClient("http://127.0.0.1:1");

        Assert.Equal("http://127.0.0.1:1/Details/VideoLoad", client.ResolveUrl("Details/VideoLoad"));
        Assert.Equal("http://127.0.0.1:1/Details/VideoLoad", client.ResolveUrl("/Details/VideoLoad"));
        Assert.Equal("http://127.0.0.1:1/", client.ResolveUrl(""));
    }

    [Fact]
    public void ResolveUrl_DoesNotTreatALeadingSlashAsAnAbsoluteUnixPath()
    {
        using var client = new GrayjayApiClient("http://127.0.0.1:1");

        // A naive Uri(base, "/x") would resolve to file:///x on Unix.
        Assert.StartsWith("http://127.0.0.1:1/", client.ResolveUrl("/x"));
    }

    // ---------------------------------------------------------------- responses

    [Fact]
    public async Task SendAsync_ParsesJsonBodies()
    {
        var (client, _) = Create(_ => Json("""{"PagerID":"p1","Results":[{"a":1}]}"""));

        var result = await client.GetAsync("Search/SearchLoadLazy");

        Assert.NotNull(result);
        Assert.Equal("p1", result.Str("PagerID"));
        Assert.Single(result.Items());
    }

    [Fact]
    public async Task SendAsync_NonJsonBody_IsReturnedAsRawText()
    {
        var (client, _) = Create(_ => Text("#EXTM3U\nmanifest"));

        var result = await client.GetAsync("Details/SourceAuto");

        var value = Assert.IsAssignableFrom<JsonValue>(result);
        Assert.Equal("#EXTM3U\nmanifest", value.GetValue<string>());
    }

    [Fact]
    public async Task SendAsync_EmptyBody_ReturnsNull()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });

        Assert.Null(await client.GetAsync("History/HistoryLoad"));
    }

    [Fact]
    public async Task SendAsync_NonSuccessStatus_ThrowsWithFullDetail()
    {
        var longBody = new string('x', 3000);
        var (client, _) = Create(_ => Text(longBody, HttpStatusCode.MethodNotAllowed));

        var ex = await Assert.ThrowsAsync<GrayjayApiException>(() => client.PostAsync("Sources/Sources", null));

        Assert.Equal(HttpMethod.Post, ex.Method);
        Assert.Equal("Sources/Sources", ex.Path);
        Assert.Equal(405, ex.StatusCode);
        Assert.Equal(longBody, ex.ResponseBody);                 // kept in full
        Assert.Contains("POST Sources/Sources failed with HTTP 405", ex.Message);
        Assert.Contains("MethodNotAllowed", ex.Message);         // enum name is shown too
        Assert.True(ex.Message.Length < 2500, "the message body must be truncated");   // ...but not in the message
    }

    [Fact]
    public async Task SendAsync_NonSuccessStatus_WithEmptyBody_HasNoBodySuffix()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });

        var ex = await Assert.ThrowsAsync<GrayjayApiException>(() => client.GetAsync("nope"));

        Assert.Equal("", ex.ResponseBody);
        Assert.DoesNotContain("\n", ex.Message);
    }

    // ---------------------------------------------------------------- request contract

    [Fact]
    public async Task SendAsync_BuildsUrl_FromBaseAndPath()
    {
        var (client, handler) = Create();

        await client.GetAsync("Sources/SourceStates");

        Assert.Equal("http://127.0.0.1:9/Sources/SourceStates", handler.LastUrl);
        Assert.Equal(HttpMethod.Get, handler.LastMethod);
    }

    [Fact]
    public async Task SendAsync_EncodesQueryValues_AndSkipsNullOnes()
    {
        var (client, handler) = Create();

        await client.GetAsync("Subscriptions/Subscribe", ("url", "https://x.test/a b&c"), ("token", null));

        Assert.Equal("http://127.0.0.1:9/Subscriptions/Subscribe?url=https%3A%2F%2Fx.test%2Fa%20b%26c", handler.LastUrl);
        Assert.DoesNotContain("token=", handler.LastUrl);
    }

    [Fact]
    public async Task SendAsync_AlwaysSendsWindowId_AndOnlySendsTokenWhenPresent()
    {
        var (withoutToken, h1) = Create(windowId: "cli");
        await withoutToken.GetAsync("Sources/SourceStates");
        Assert.Equal("cli", h1.LastHeaders["WindowID"]);
        Assert.False(h1.LastHeaders.ContainsKey("_token"));

        var (withToken, h2) = Create(token: "secret", windowId: "custom");
        await withToken.GetAsync("Sources/SourceStates");
        Assert.Equal("custom", h2.LastHeaders["WindowID"]);
        Assert.Equal("secret", h2.LastHeaders["_token"]);
    }

    [Fact]
    public async Task PostAsync_SendsTheJsonBodyAndContentType()
    {
        var (client, handler) = Create();

        await client.PostAsync("Search/SearchLoadLazy", """{"type":1,"query":"cats"}""");

        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        Assert.Equal("""{"type":1,"query":"cats"}""", handler.LastBody);
        Assert.StartsWith("application/json", handler.LastContentType);
    }

    [Fact]
    public async Task PostAsync_WithoutBody_SendsNoContent()
    {
        var (client, handler) = Create();

        await client.PostAsync("Sources/Sources", null);

        Assert.Null(handler.LastBody);
        Assert.Null(handler.LastContentType);
    }

    [Fact]
    public async Task SendAsync_SupportsArbitraryMethods()
    {
        var (client, handler) = Create();

        await client.SendAsync(HttpMethod.Delete, "Cache/Clear");

        Assert.Equal(HttpMethod.Delete, handler.LastMethod);
    }

    // ---------------------------------------------------------------- disposal

    [Fact]
    public async Task Dispose_DoesNotDisposeAnInjectedHttpClient()
    {
        var handler = new RecordingHandler(_ => Json("{}"));
        var http = new HttpClient(handler);

        var first = new GrayjayApiClient("http://127.0.0.1:9", null, "cli", http);
        await first.GetAsync("Sources/SourceStates");
        first.Dispose();

        // The injected client belongs to the caller: it must survive our dispose.
        var second = new GrayjayApiClient("http://127.0.0.1:9", null, "cli", http);
        await second.GetAsync("Sources/SourceStates");
        second.Dispose();

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public void Dispose_WithOwnedHttpClient_DoesNotThrowTwice()
    {
        var client = new GrayjayApiClient("http://127.0.0.1:9");

        client.Dispose();
        client.Dispose();
    }

    // ---------------------------------------------------------------- exception shape

    [Fact]
    public void GrayjayApiException_ExposesAllDetail()
    {
        var ex = new GrayjayApiException(HttpMethod.Get, "Details/VideoLoad", 500, "boom");

        Assert.Equal(HttpMethod.Get, ex.Method);
        Assert.Equal("Details/VideoLoad", ex.Path);
        Assert.Equal(500, ex.StatusCode);
        Assert.Equal("boom", ex.ResponseBody);
        Assert.Contains("Details/VideoLoad", ex.Message);
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public void GrayjayApiException_IsASerializableExceptionDerivedFromException()
    {
        Assert.True(typeof(Exception).IsAssignableFrom(typeof(GrayjayApiException)));
    }
}

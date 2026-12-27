using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Grayjay.Cli.Client;

/// <summary>Thrown when the Grayjay API returns a non-success status code.</summary>
public sealed class GrayjayApiException : Exception
{
    public HttpMethod Method { get; }
    public string Path { get; }
    public int StatusCode { get; }
    public string ResponseBody { get; }

    public GrayjayApiException(HttpMethod method, string path, int statusCode, string responseBody)
        : base($"{method} {path} failed with HTTP {statusCode} ({(HttpStatusCode)statusCode})."
               + (string.IsNullOrWhiteSpace(responseBody) ? "" : $"\n{Truncate(responseBody)}"))
    {
        Method = method;
        Path = path;
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    private static string Truncate(string s) => s.Length <= 2000 ? s : s[..2000] + "…";
}

/// <summary>
/// Client for Grayjay's REST API.
///
/// Responses are passed through as <see cref="JsonNode"/> rather than being remapped to
/// duplicate DTOs: the API already speaks Grayjay's own JSON shapes, and keeping the
/// client dumb means it cannot drift from the server.
///
/// Auth: every request carries the <c>_token</c> header (upstream <c>TokenMiddleware</c>)
/// and a <c>WindowID</c> header. The latter selects which upstream <c>WindowState</c>
/// the request operates on; using a dedicated id keeps the CLI's playback/detail state
/// separate from a desktop app's windows (upstream auto-creates state for unknown ids).
/// </summary>
public sealed class GrayjayApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public string BaseUrl { get; }
    public string? Token { get; }
    public string WindowId { get; }

    public GrayjayApiClient(string baseUrl, string? token = null, string windowId = "cli", HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ArgumentException("Base URL is required.", nameof(baseUrl));

        BaseUrl = baseUrl.TrimEnd('/');
        Token = token;
        WindowId = windowId;

        _ownsHttp = http is null;
        _http = http ?? new HttpClient();

        // Only configure a client we created: touching HttpClient.Timeout after the caller
        // has already used theirs throws InvalidOperationException.
        if (_ownsHttp)
            _http.Timeout = TimeSpan.FromMinutes(10);
    }

    private HttpRequestMessage BuildRequest(
        HttpMethod method,
        string path,
        IEnumerable<KeyValuePair<string, string?>>? query,
        string? jsonBody)
    {
        var url = BaseUrl + "/" + path.TrimStart('/');

        if (query is not null)
        {
            var parts = query
                .Where(kv => kv.Value is not null)
                .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}")
                .ToList();
            if (parts.Count > 0)
                url += (url.Contains('?') ? "&" : "?") + string.Join("&", parts);
        }

        var request = new HttpRequestMessage(method, url);
        if (Token is not null)
            request.Headers.TryAddWithoutValidation("_token", Token);
        request.Headers.TryAddWithoutValidation("WindowID", WindowId);

        if (jsonBody is not null)
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        return request;
    }

    /// <summary>Absolute URL for a path (or passes through an already-absolute http(s) URL).</summary>
    public string ResolveUrl(string pathOrUrl)
        // Note: a leading "/" parses as an absolute file:// URI on Unix, so only http(s)
        // is treated as already-absolute here.
        => pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? pathOrUrl
            : $"{BaseUrl}/{pathOrUrl.TrimStart('/')}";

    public async Task<JsonNode?> SendAsync(
        HttpMethod method,
        string path,
        IEnumerable<KeyValuePair<string, string?>>? query = null,
        string? jsonBody = null,
        CancellationToken cancellationToken = default)
    {
        using var request = BuildRequest(method, path, query, jsonBody);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new GrayjayApiException(method, path, (int)response.StatusCode, body);

        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            // Non-JSON payload (e.g. a DASH manifest or plain text).
            return JsonValue.Create(body);
        }
    }

    public Task<JsonNode?> GetAsync(string path, params (string Key, string? Value)[] query)
        => SendAsync(HttpMethod.Get, path, ToPairs(query));

    public Task<JsonNode?> PostAsync(string path, string? jsonBody, params (string Key, string? Value)[] query)
        => SendAsync(HttpMethod.Post, path, ToPairs(query), jsonBody);

    private static List<KeyValuePair<string, string?>> ToPairs((string Key, string? Value)[] query)
        => query.Select(q => new KeyValuePair<string, string?>(q.Key, q.Value)).ToList();

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}

/// <summary>
/// Case-insensitive helpers for reading Grayjay's JSON without binding to C# models.
/// </summary>
public static class Json
{
    public static JsonNode? Prop(this JsonNode? node, string name)
    {
        if (node is not JsonObject obj)
            return null;

        foreach (var kv in obj)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }

        return null;
    }

    public static string? Str(this JsonNode? node, string name)
    {
        var value = node.Prop(name);
        if (value is null)
            return null;
        return value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString().Trim('"');
    }

    public static long? Num(this JsonNode? node, string name)
    {
        var value = node.Prop(name);
        if (value is JsonValue v && v.TryGetValue<long>(out var n))
            return n;
        return null;
    }

    public static bool? Bool(this JsonNode? node, string name)
    {
        var value = node.Prop(name);
        if (value is JsonValue v && v.TryGetValue<bool>(out var b))
            return b;
        return null;
    }

    /// <summary>The list under <c>name</c>, tolerating a bare array payload.</summary>
    public static IReadOnlyList<JsonNode?> Items(this JsonNode? node, string name = "Results")
    {
        var target = node.Prop(name) ?? (node is JsonArray ? node : null);
        if (target is JsonArray array)
            return array.ToList();
        return Array.Empty<JsonNode?>();
    }

    public static bool HasMore(this JsonNode? node)
        => node.Bool("HasMore") ?? node.Bool("hasMore") ?? false;
}

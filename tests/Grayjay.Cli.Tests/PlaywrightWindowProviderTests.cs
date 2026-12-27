using Grayjay.Cli.Login;
using Grayjay.ClientServer;
using Grayjay.Engine.Models.Comments;
using Microsoft.Playwright;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>Shares one Chromium instance across the provider tests (launching it is slow).</summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    public const string HeadlessVariable = "GRAYJAY_CLI_BROWSER_HEADLESS";
    public const string BrowserVariable = "GRAYJAY_CLI_BROWSER";

    public PlaywrightWindowProvider Provider { get; private set; } = null!;

    public Task InitializeAsync()
    {
        // The suite must never pop a window on a developer's desktop.
        Environment.SetEnvironmentVariable(HeadlessVariable, "1");
        Provider = new PlaywrightWindowProvider();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await Provider.DisposeAsync();
}

/// <summary>
/// <see cref="PlaywrightWindowProvider"/> — the <see cref="IWindowProvider"/> the CLI hands to
/// Grayjay so plugin login/captcha work headless. The important contract is the one upstream
/// login relies on: every request the page makes is offered to the handler, Cookie header
/// included.
/// </summary>
public class PlaywrightWindowProviderTests : IClassFixture<BrowserFixture>
{
    private readonly PlaywrightWindowProvider _provider;

    public PlaywrightWindowProviderTests(BrowserFixture fixture) => _provider = fixture.Provider;

    [Fact]
    public void Headless_FollowsTheEnvironmentVariable()
    {
        var original = Environment.GetEnvironmentVariable(BrowserFixture.HeadlessVariable);

        try
        {
            Environment.SetEnvironmentVariable(BrowserFixture.HeadlessVariable, "1");
            Assert.True(PlaywrightWindowProvider.Headless);

            Environment.SetEnvironmentVariable(BrowserFixture.HeadlessVariable, null);
            Assert.False(PlaywrightWindowProvider.Headless);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserFixture.HeadlessVariable, original ?? "1");
        }
    }

    [Fact]
    public async Task GetBrowserAsync_LaunchesAConnectedBrowser_AndReusesIt()
    {
        var browser = await _provider.GetBrowserAsync();

        Assert.NotNull(browser);
        Assert.True(browser.IsConnected);
        Assert.Same(browser, await _provider.GetBrowserAsync());
    }

    [Fact]
    public async Task CreateWindowAsync_LoadsThePage_RunsBeforeLoad_AndRaisesOnClosedOnce()
    {
        await using var server = new TestHttpServer();
        var beforeLoadWindow = (IWindow?)null;
        var closed = 0;

        var window = await _provider.CreateWindowAsync(
            server.LoginUrl, "fixture", 800, 600, 0, 0, w =>
            {
                beforeLoadWindow = w;
                return Task.CompletedTask;
            });

        Assert.NotNull(window);
        Assert.Same(window, beforeLoadWindow);
        Assert.NotNull(await server.WaitForAsync(r => r.Path == "/login.html"));   // the page was really loaded

        window.OnClosed += () => Interlocked.Increment(ref closed);

        await window.CloseAsync();
        await window.CloseAsync();   // closing twice must not double-report

        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task CreateInterceptorWindowAsync_CapturesRequestsIncludingTheCookieHeader()
    {
        await using var server = new TestHttpServer();
        var captured = new List<InterceptorRequest>();

        var window = await _provider.CreateInterceptorWindowAsync(
            "login", server.LoginUrl, "GrayjayFixture/1.0", false, null,
            request => { lock (captured) captured.Add(request); });

        Assert.NotNull(window);

        // Upstream subscribes as soon as it has the window; interception is reported from then on.
        window.OnClosed += () => { };

        // The page sets a cookie and navigates; the interceptor must see that follow-up
        // request with the Cookie header - this is exactly what upstream matches cookiesToFind against.
        var withCookie = await server.WaitForAsync(r => r.Path == "/done.html" && r.Cookie is not null);

        Assert.NotNull(withCookie);
        Assert.Contains("fixture_session=abc123", withCookie!.Cookie);

        InterceptorRequest? capturedCookie = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (capturedCookie is null && DateTime.UtcNow < deadline)
        {
            lock (captured)
                capturedCookie = captured.FirstOrDefault(c =>
                    c.Url.EndsWith("/done.html", StringComparison.Ordinal) && c.Headers.ContainsKey("Cookie"));

            if (capturedCookie is null)
                await Task.Delay(50);
        }

        Assert.NotNull(capturedCookie);
        Assert.Equal("GET", capturedCookie!.Method);
        Assert.Contains(capturedCookie.Headers["Cookie"], v => v.Contains("fixture_session=abc123"));

        await window.CloseAsync();
    }

    [Fact]
    public async Task CreateInterceptorWindowAsync_AppliesTheUserAgentAndTheInitScript()
    {
        await using var server = new TestHttpServer();

        var window = await _provider.CreateInterceptorWindowAsync(
            "login", server.LoginUrl, "GrayjayFixture/1.0", false, "fetch('/injected')",
            _ => { });

        Assert.NotNull(window);

        var page = await server.WaitForAsync(r => r.Path == "/login.html");
        Assert.NotNull(page);
        Assert.Equal("GrayjayFixture/1.0", page!.UserAgent);

        // AddInitScript runs before the page's own scripts, so this fires on load.
        Assert.NotNull(await server.WaitForAsync(r => r.Path == "/injected"));

        await window.CloseAsync();
    }

    /// <summary>
    /// The login command's completion signal. Upstream's SourceLogin answers while the browser
    /// window is still open and only stores the captured auth when that window closes, so the
    /// CLI must be able to see both: that a window exists, and when it is gone.
    /// </summary>
    [Fact]
    public async Task LoginWindowTracking_ReportsTheOpenWindowAndItsClose()
    {
        await using var server = new TestHttpServer();

        var window = await _provider.CreateInterceptorWindowAsync(
            "login", server.LoginUrl, "GrayjayFixture/1.0", false, null, _ => { });

        var closed = _provider.WaitForLoginWindowAsync();

        Assert.NotNull(window);
        Assert.NotNull(closed);
        Assert.False(closed!.IsCompleted);   // still open: the login is not done yet

        await _provider.CloseLoginWindowAsync();

        await closed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(closed.IsCompleted);
    }

    [Fact]
    public async Task LoginWindowTracking_IsEmptyBeforeAnyLoginWindowExists()
    {
        await using var provider = new PlaywrightWindowProvider();

        Assert.Null(provider.WaitForLoginWindowAsync());
        await provider.CloseLoginWindowAsync();   // nothing to close: a no-op, not a crash
    }

    /// <summary>
    /// Interception reaches upstream the way CEF does it: only once the caller owns the window
    /// (its OnClosed subscription is what stores a login), and one request at a time in the
    /// order the page made them. Upstream's handler accumulates urlFound and the header/cookie
    /// maps in plain variables, so overlapping or reordered reports silently lose the login -
    /// the failure mode this contract exists to prevent.
    /// </summary>
    [Fact]
    public async Task CreateInterceptorWindowAsync_ReportsRequestsAfterOwnership_AndInOrder()
    {
        await using var server = new TestHttpServer();
        var reported = new List<string>();

        var window = await _provider.CreateInterceptorWindowAsync(
            "login", server.LoginUrl, "GrayjayFixture/1.0", false, null,
            request => { lock (reported) reported.Add(request.Url); });

        Assert.NotNull(window);

        // The flow has already run (the page set its cookie and navigated), but nothing may be
        // reported while the caller has not taken the window: a completion reported before then
        // cannot be closed, and so cannot be stored.
        await Task.Delay(500);
        lock (reported)
            Assert.Empty(reported);

        window.OnClosed += () => { };   // upstream's subscription: it has the window now

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (reported)
            {
                if (reported.Any(url => url.Contains("/done.html", StringComparison.Ordinal)))
                    break;
            }

            await Task.Delay(25);
        }

        var order = new List<string>();
        lock (reported)
            order.AddRange(reported.Where(url =>
                url.Contains("/login.html", StringComparison.Ordinal) || url.Contains("/done.html", StringComparison.Ordinal)));

        Assert.Equal(2, order.Count);
        Assert.Contains("/login.html", order[0]);
        Assert.Contains("/done.html", order[1]);

        await window.CloseAsync();
    }

    [Fact]
    public async Task DialogMethods_ReportNoSelection()
    {
        var directory = _provider.ShowDirectoryDialogAsync();

        Assert.NotNull(directory);
        Assert.Null(await directory!);
        Assert.Null(await _provider.ShowFileDialogAsync(Array.Empty<(string, string)>()));
        Assert.Null(await _provider.ShowSaveFileDialogAsync("file", Array.Empty<(string, string)>()));
    }

    [Fact]
    public async Task WindowMembersThatTheCliDoesNotUse_CompleteImmediately()
    {
        await using var server = new TestHttpServer();

        var window = await _provider.CreateWindowAsync(server.LoginUrl, "fixture", 640, 480);

        Assert.True(window.SetRequestProxyAsync("http://127.0.0.1:1", _ => throw new NotSupportedException()).IsCompletedSuccessfully);
        Assert.True(window.SetRequestModifier(r => r).IsCompletedSuccessfully);
        await window.ConfigureLiveChatViewAsync(1, new LiveChatWindowDescriptor());

        await window.CloseAsync();
    }

    [Fact]
    public async Task GetBrowserAsync_WithAnUnusableBrowserPath_ExplainsHowToFixIt()
    {
        var original = Environment.GetEnvironmentVariable(BrowserFixture.BrowserVariable);
        var provider = new PlaywrightWindowProvider();

        try
        {
            Environment.SetEnvironmentVariable(BrowserFixture.BrowserVariable, "/nonexistent/chromium-binary");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetBrowserAsync());

            Assert.Contains("Could not launch Chromium", ex.Message);
            Assert.Contains("GRAYJAY_CLI_BROWSER", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserFixture.BrowserVariable, original);
            await provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_ClosesTheBrowser_AndRefusesFurtherUse()
    {
        var provider = new PlaywrightWindowProvider();

        var browser = await provider.GetBrowserAsync();
        Assert.True(browser.IsConnected);

        await provider.DisposeAsync();
        await provider.DisposeAsync();   // idempotent

        // The browser is really gone (Playwright reports this as ObjectDisposedException)...
        await Assert.ThrowsAnyAsync<Exception>(() => browser.NewPageAsync());
        // ...and the provider refuses to hand it out again.
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => provider.GetBrowserAsync());
    }
}

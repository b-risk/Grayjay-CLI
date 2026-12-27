using Grayjay.ClientServer;
using Grayjay.Engine.Models.Comments;
using Microsoft.Playwright;
using PocLogger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.Cli.Login;

/// <summary>
/// A Playwright-driven <see cref="IWindowProvider"/>, so plugin login and captcha work
/// without CEF and without a display.
///
/// Why this exists: upstream throws
/// <c>NotImplementedException("Running headless, login only supported in UI application mode")</c>
/// whenever <see cref="GrayjayServer.WindowProvider"/> is null, because its login flow
/// (<c>StatePlugins.AuthenticatePlugin</c>) needs a browser window that it can observe:
/// it opens the plugin's <c>loginUrl</c>, watches the requests the page makes, and captures
/// the headers/cookies it was told to look for (<c>headersToFind</c>,
/// <c>domainHeadersToFind</c>, <c>cookiesToFind</c>). All of that capture, verification and
/// encrypted storage stays upstream code - this class only supplies the window.
///
/// Browser choice, in order:
///   1. GRAYJAY_CLI_BROWSER         - explicit path to a Chromium/Chrome binary
///   2. Playwright's own Chromium   - used from its browser cache
///
/// Environment:
///   GRAYJAY_CLI_BROWSER_HEADLESS=1   run the browser without a visible window. Off by
///                                    default, because signing in and solving captchas is
///                                    an interactive act a human has to perform.
///   GRAYJAY_CLI_BROWSER             path to a browser executable to use instead.
/// </summary>
public sealed class PlaywrightWindowProvider : IWindowProvider, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _disposed;

    private PlaywrightWindow? _loginWindow;
    private Task? _loginWindowClosed;

    /// <summary>
    /// Visible windows by default: login/captcha need a human.
    /// </summary>
    public static bool Headless =>
        Environment.GetEnvironmentVariable("GRAYJAY_CLI_BROWSER_HEADLESS") == "1";

    /// <summary>
    /// Completes when the most recent login (interceptor) window closes, or null when this
    /// process has not opened one.
    ///
    /// This exists because of an asymmetry in the upstream login flow: <c>Sources/SourceLogin</c>
    /// answers as soon as the browser window is open, and the auth it captured is stored from
    /// the window's own close handler. A one-shot CLI that returned on the HTTP response could
    /// therefore tear the process down while the capture/save was still in flight - which is
    /// exactly how it used to lose a login every few runs. The login command waits on this
    /// (and on the resulting plugin state) before it exits.
    /// </summary>
    public Task? WaitForLoginWindowAsync() => Volatile.Read(ref _loginWindowClosed);

    /// <summary>
    /// Closes the login window, which is what makes upstream conclude the flow and store what
    /// it captured. Used when nothing else closed it, so the CLI does not exit with the
    /// decision unmade.
    /// </summary>
    public Task CloseLoginWindowAsync()
    {
        var window = Volatile.Read(ref _loginWindow);
        return window is null ? Task.CompletedTask : window.CloseAsync();
    }

    public async Task<IBrowser> GetBrowserAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_browser is not null && _browser.IsConnected)
                return _browser;

            _playwright ??= await Playwright.CreateAsync().ConfigureAwait(false);

            var executable = Environment.GetEnvironmentVariable("GRAYJAY_CLI_BROWSER");

            try
            {
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = Headless,
                    ExecutablePath = string.IsNullOrWhiteSpace(executable) ? null : executable,
                    // Containers and some hardened distros need these.
                    Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" }
                }).ConfigureAwait(false);
            }
            catch (PlaywrightException ex)
            {
                throw new InvalidOperationException(
                    "Could not launch Chromium for the login window. If the browser is missing, install it with:\n" +
                    "  pwsh src/Grayjay.Cli/bin/Debug/net8.0/playwright.ps1 install chromium\n" +
                    "or point GRAYJAY_CLI_BROWSER at an existing Chromium/Chrome binary.\n" +
                    "Underlying error: " + ex.Message, ex);
            }

            return _browser;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IWindow> CreateWindowAsync(string url, string title, int preferredWidth, int preferredHeight,
        int minimumWidth = 0, int minimumHeight = 0, Func<IWindow, Task>? beforeLoad = null)
    {
        var browser = await GetBrowserAsync().ConfigureAwait(false);

        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize
            {
                Width = preferredWidth > 0 ? preferredWidth : 1024,
                Height = preferredHeight > 0 ? preferredHeight : 768
            }
        }).ConfigureAwait(false);

        var page = await context.NewPageAsync().ConfigureAwait(false);
        var window = new PlaywrightWindow(context, page, title);

        if (beforeLoad is not null)
            await beforeLoad(window).ConfigureAwait(false);

        await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded })
            .ConfigureAwait(false);

        return window;
    }

    public async Task<IWindow> CreateInterceptorWindowAsync(string title, string url, string userAgent,
        bool useMobileEmulation, string? injectJs, Action<InterceptorRequest> handler,
        CancellationToken cancellationToken = default)
    {
        var browser = await GetBrowserAsync().ConfigureAwait(false);

        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            // The plugin dictates the user agent; mobile plugins rely on the mobile UA and a
            // mobile viewport, otherwise sites serve a different (often unusable) page.
            UserAgent = string.IsNullOrWhiteSpace(userAgent) ? null : userAgent,
            ViewportSize = useMobileEmulation
                ? new ViewportSize { Width = 390, Height = 844 }
                : new ViewportSize { Width = 1280, Height = 800 },
            IsMobile = useMobileEmulation,
            HasTouch = useMobileEmulation,
            DeviceScaleFactor = useMobileEmulation ? 3 : 1
        }).ConfigureAwait(false);

        // Upstream passes a script that clicks the plugin's declared login button on load.
        if (!string.IsNullOrWhiteSpace(injectJs))
            await context.AddInitScriptAsync(injectJs).ConfigureAwait(false);

        var page = await context.NewPageAsync().ConfigureAwait(false);
        var window = new PlaywrightWindow(context, page, title);
        var feed = new InterceptorFeed();

        // Every request the page makes is offered to upstream's capture logic: the same
        // observable surface CEF's interceptor window provides, and the same contract - CEF
        // hands requests over synchronously, one at a time, in order (see Capture).
        page.Request += (_, request) => Capture(request, handler, feed, window);

        if (cancellationToken.CanBeCanceled)
            cancellationToken.Register(() => _ = window.CloseAsync());

        Volatile.Write(ref _loginWindow, window);
        Volatile.Write(ref _loginWindowClosed, window.Closed);

        LoginTrace($"interceptor window '{title}' created");

        await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded })
            .ConfigureAwait(false);

        LoginTrace($"login page loaded: {url}; handing the window to upstream");

        return window;
    }

    /// <summary>
    /// GRAYJAY_CLI_DEBUG=1 traces the login window lifecycle on stderr, which is what you need
    /// when a login "succeeds" but the auth does not persist: it shows whether upstream closed
    /// the window (its way of saying the flow finished) or the CLI tore it down first.
    /// </summary>
    private static void LoginTrace(string message)
    {
        if (Environment.GetEnvironmentVariable("GRAYJAY_CLI_DEBUG") == "1")
            Console.Error.WriteLine($"[login][{DateTime.UtcNow:HH:mm:ss.fff}] {message}");
    }

    /// <summary>
    /// Reports one page request to upstream's capture handler the way CEF's interceptor does:
    /// one request at a time, in the order the page made them, and not before the caller has
    /// taken ownership of the window.
    ///
    /// That is a contract, not a nicety. Upstream's handler keeps <c>urlFound</c> and the
    /// header/cookie maps in plain local variables with no synchronization, so overlapping or
    /// reordered deliveries race on them: a stale write can undo the very completion it was
    /// reporting. That is how the CLI used to lose about one login in ten while still
    /// reporting success - the capture looked perfect and upstream concluded "not logged in".
    /// </summary>
    private static void Capture(IRequest request, Action<InterceptorRequest> handler, InterceptorFeed feed,
        PlaywrightWindow window)
    {
        feed.Post(async () =>
        {
            // The caller subscribes to OnClosed as soon as it has the window; that subscription
            // is what stores the captured auth. Reporting earlier would let a flow complete
            // while upstream still has no window to close, and nothing would be stored.
            await Task.WhenAny(window.Observed, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);

            // AllHeadersAsync (not Headers) is required: it is the only projection that includes
            // the Cookie header, which upstream matches against the plugin's cookiesToFind.
            try
            {
                var headers = await request.AllHeadersAsync().ConfigureAwait(false);

                var collected = new Dictionary<string, List<string>>(StringComparer.InvariantCultureIgnoreCase);
                foreach (var header in headers)
                    collected[header.Key] = new List<string> { header.Value };

                var cookieNames = collected.TryGetValue("Cookie", out var cookieValues)
                    ? string.Join(";", cookieValues
                        .SelectMany(value => value.Split(';'))
                        .Select(pair => pair.Split('=')[0].Trim())
                        .Where(name => name.Length > 0))
                    : "-";
                LoginTrace($"capture -> {request.Method} {request.Url} cookies=[{cookieNames}]");

                handler(new InterceptorRequest
                {
                    Url = request.Url,
                    Method = request.Method,
                    Headers = collected
                });
            }
            catch (Exception ex)
            {
                PocLogger.w(nameof(PlaywrightWindowProvider), "Could not capture request headers: " + ex.Message);
            }
        });
    }

    /// <summary>
    /// Hands interceptions to upstream one at a time, in the order the page made them, the way
    /// CEF's request modifier does. Each delivery waits for the one before it, so upstream's
    /// unsynchronized capture state is never touched by two callers at once.
    /// </summary>
    private sealed class InterceptorFeed
    {
        private readonly object _sync = new();
        private Task _previous = Task.CompletedTask;

        public void Post(Func<Task> delivery)
        {
            lock (_sync)
            {
                var previous = _previous;
                _previous = Task.Run(async () =>
                {
                    // A delivery that fails must not stall the ones queued behind it.
                    try
                    {
                        await previous.ConfigureAwait(false);
                    }
                    catch
                    {
                        // already reported by the delivery itself
                    }

                    try
                    {
                        await delivery().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        PocLogger.w(nameof(PlaywrightWindowProvider), "Interceptor delivery failed: " + ex.Message);
                    }
                });
            }
        }
    }

    // ---- Not applicable to a CLI: there is no file-chooser UI to drive. ----

    public Task<string>? ShowDirectoryDialogAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null)!;

    public Task<string?> ShowFileDialogAsync((string name, string pattern)[] filters, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);

    public Task<string?> ShowSaveFileDialogAsync(string name, (string name, string pattern)[] filters, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);

    public async ValueTask DisposeAsync()
    {
        _disposed = true;

        try
        {
            if (_browser is not null)
                await _browser.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PocLogger.w(nameof(PlaywrightWindowProvider), "Error closing browser: " + ex.Message);
        }

        _browser = null;
        _playwright?.Dispose();
        _playwright = null;
        _gate.Dispose();
    }

    /// <summary>A browser context/page pair presented to upstream as an <see cref="IWindow"/>.</summary>
    private sealed class PlaywrightWindow : IWindow
    {
        private readonly IBrowserContext _context;
        private readonly IPage _page;
        private readonly string _title;
        private int _closed;
        private Action? _onClosed;

        private readonly TaskCompletionSource _observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// How upstream learns the flow is over (it stores the captured auth from this handler).
        /// Subscribing is also how it takes ownership of the window, which the interceptor feed
        /// waits for before reporting requests.
        /// </summary>
        public event Action? OnClosed
        {
            add
            {
                _onClosed += value;
                _observed.TrySetResult();
            }
            remove => _onClosed -= value;
        }

        /// <summary>Completes once the caller has subscribed: it has the window and can react to it.</summary>
        public Task Observed => _observed.Task;

        /// <summary>Completes when the window is closed and its close handlers have run.</summary>
        public Task Closed => _closedSignal.Task;

        public PlaywrightWindow(IBrowserContext context, IPage page, string title)
        {
            _context = context;
            _page = page;
            _title = title;

            // Closing the window by hand (the user's way of saying "I'm done") must reach
            // upstream, which turns it into the result of the login attempt.
            _page.Close += (_, _) => _ = CloseAsync();
            _context.Close += (_, _) => _ = CloseAsync();
        }

        public async Task CloseAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                // Someone else is closing it (or already did): report the same completion.
                await Closed.ConfigureAwait(false);
                return;
            }

            LoginTrace($"closing window '{_title}'");

            try
            {
                await _context.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PocLogger.w(nameof(PlaywrightWindowProvider), $"Error closing window '{_title}': {ex.Message}");
            }

            try
            {
                LoginTrace($"raising OnClosed for '{_title}'");
                _onClosed?.Invoke();
            }
            catch (Exception ex)
            {
                PocLogger.e(nameof(PlaywrightWindowProvider), "OnClosed handler failed", ex);
            }
            finally
            {
                _closedSignal.TrySetResult();
            }
        }

        /// <summary>
        /// Intercepting and rewriting page requests is how CEF implements proxying for a
        /// window (live chat, casting). Plugin login never uses it, so this is a documented
        /// no-op rather than a silent lie: nothing is being filtered.
        /// </summary>
        public Task SetRequestProxyAsync(string url, Func<WindowRequest, Task<WindowResponse>> handler, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetRequestModifier(Func<WindowRequest, WindowRequest> handler)
            => Task.CompletedTask;

        /// <summary>Live chat is rendered in the UI app, never by this CLI.</summary>
        public Task ConfigureLiveChatViewAsync(int viewId, LiveChatWindowDescriptor descriptor)
            => Task.CompletedTask;
    }
}

using Grayjay.ClientServer;

namespace Grayjay.Cli.Host;

public sealed class GrayjayHostOptions
{
    /// <summary>
    /// Server mode: listen on all interfaces (port 11338) instead of loopback with a
    /// random port. Matches upstream's <c>--server</c>.
    /// </summary>
    public bool ServerMode { get; init; }

    /// <summary>Optional upstream reverse-proxy target for /web (upstream <c>-proxy</c>).</summary>
    public string? ProxyUrl { get; init; }

    /// <summary>
    /// Require the <c>_token</c> header on API calls. On by default: it is upstream's
    /// setting, and every client that can send headers (this CLI, the desktop app) relies
    /// on it.
    ///
    /// Turning it off is for clients that cannot send headers - an external media player
    /// given a playback url, for one. It is only safe because a loopback server is
    /// reachable by the user's own processes alone; with <see cref="ServerMode"/> it would
    /// expose the whole API untoken'd on every interface.
    /// </summary>
    public bool TokenSecurity { get; init; } = true;

    /// <summary>Explicit token to register; a random one is generated when null.</summary>
    public string? Token { get; init; }

    /// <summary>
    /// Supply a window provider to enable login/captcha in headless mode. Null keeps
    /// upstream's "UI only" behaviour; we pass our Playwright provider here.
    /// </summary>
    public IWindowProvider? WindowProvider { get; init; }

    /// <summary>Seconds to wait for the embedded server to report it started.</summary>
    public int StartupTimeoutSeconds { get; init; } = 90;

    /// <summary>
    /// Raise the engine's log to Verbose for this run (<c>grayjay-cli --verbose</c>). Without
    /// it the console follows the shared Grayjay log level, which defaults to Warning.
    /// </summary>
    public bool Verbose { get; init; }
}

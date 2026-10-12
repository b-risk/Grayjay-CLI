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
    /// Require the <c>_token</c> header on API calls. Keep this on: it is upstream's
    /// default and the reason headless mode was disabled without it.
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
}

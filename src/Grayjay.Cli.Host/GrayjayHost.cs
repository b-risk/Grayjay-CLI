using Grayjay.ClientServer;
using Grayjay.ClientServer.Constants;
using Grayjay.ClientServer.Settings;
using Grayjay.ClientServer.States;
using Grayjay.Engine.Packages;
using JustCef;

using PocLogger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.Cli.Host;

/// <summary>
/// Boots Grayjay's upstream <see cref="StateApp"/> + <see cref="GrayjayServer"/>
/// in headless mode and exposes the resulting loopback API endpoint.
///
/// This is the headless equivalent of <c>Grayjay.Desktop.CEF/Program.cs</c> minus
/// the CEF window: it starts the same CEF browser process (when the build ships the
/// runtime) and hands it to the engine, but opens no window of its own. Everything
/// else (plugins, settings, SQLite, encrypted auth) is upstream code executing in-process.
/// </summary>
public sealed class GrayjayHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Task _serverTask;
    private readonly JustCefProcess? _cef;

    public GrayjayServer Server { get; }
    public string BaseUrl { get; }
    public string? Token { get; }

    private GrayjayHost(GrayjayServer server, string baseUrl, string? token, CancellationTokenSource cts, Task serverTask, JustCefProcess? cef)
    {
        Server = server;
        BaseUrl = baseUrl;
        Token = token;
        _cts = cts;
        _serverTask = serverTask;
        _cef = cef;
    }

    public static async Task<GrayjayHost> StartAsync(GrayjayHostOptions options, CancellationToken cancellationToken = default)
    {
        GrayjayLogging.Initialize(options.Verbose);

        // Upstream "DEV" marker enables the developer/embedded-source plugin.
        GrayjayDevSettings.Instance.DeveloperMode = File.Exists(Path.Combine(Directories.Base, "DEV"));

        // Browser-backed plugins need a CEF process to exist before they use the engine's
        // browser package, so start one first and hand it over - the same order upstream's
        // desktop shell uses. Without it the package refuses every call, which is what made
        // browser-backed plugin calls (the official YouTube plugin, for one) never complete.
        var cef = await CefRuntime.TryStartAsync(options.Verbose, cancellationToken).ConfigureAwait(false);
        if (cef != null)
            PackageBrowser.Process = cef;

        try
        {
            // Initialise plugins, database, encryption provider, subscription cache, etc.
            await StateApp.Startup().ConfigureAwait(false);

            var cts = new CancellationTokenSource();
            // A null provider is meaningful upstream: it is how the engine is told that this host
            // cannot open login/captcha windows (GRAYJAY_CLI_NO_WINDOWS=1).
            var server = new GrayjayServer(
                options.WindowProvider!,
                isHeadlessMode: true,
                isServerMode: options.ServerMode,
                tokenSecurity: options.TokenSecurity);

            var serverTask = Task.Run(async () =>
            {
                try
                {
                    // Null means "no outbound proxy", which is what upstream expects by default.
                    await server.RunServerAsync(options.ProxyUrl!, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { /* expected on shutdown */ }
                catch (Exception ex)
                {
                    PocLogger.e(nameof(GrayjayHost), "Grayjay server terminated with an error.", ex);
                }
            });

            if (!server.StartedResetEvent.Wait(TimeSpan.FromSeconds(options.StartupTimeoutSeconds)))
                throw new TimeoutException($"Grayjay server did not start within {options.StartupTimeoutSeconds}s.");

            string? token = null;
            if (options.TokenSecurity)
            {
                token = string.IsNullOrWhiteSpace(options.Token) ? Guid.NewGuid().ToString("N") : options.Token!;
                server.RegisterToken(token);
            }

            return new GrayjayHost(server, server.BaseUrl!, token, cts, serverTask, cef);
        }
        catch
        {
            DisposeCef(cef);
            ShutdownEngine();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { /* ignore */ }
        await Task.WhenAny(_serverTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        DisposeCef(_cef);
        ShutdownEngine();
    }

    /// <summary>
    /// Runs the rest of upstream's exit sequence (Grayjay.Desktop.CEF/Program.cs): aside from
    /// stopping the thread pools and the subscription/window states, this cancels
    /// <see cref="StateApp.AppCancellationToken"/>, which is what ends the loop threads
    /// <see cref="StateApp.Startup"/> started. Those are plain foreground threads (the plugin
    /// update loop sleeps in a second-long cycle, and never returns), so while one is alive the
    /// runtime keeps the process up and a finished command looks like a hang.
    /// </summary>
    private static void ShutdownEngine()
    {
        try { StateApp.Shutdown(); }
        catch (Exception ex) { PocLogger.w(nameof(GrayjayHost), "Engine shutdown reported an error.", ex); }
    }

    /// <summary>
    /// Stops the browser process this host started, if it is still the one the engine holds.
    /// </summary>
    private static void DisposeCef(JustCefProcess? cef)
    {
        if (cef == null)
            return;

        if (ReferenceEquals(PackageBrowser.Process, cef))
            PackageBrowser.Process = null;

        try { cef.Dispose(); } catch { /* ignore */ }
    }
}

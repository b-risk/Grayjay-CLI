using Grayjay.ClientServer;
using Grayjay.ClientServer.Constants;
using Grayjay.ClientServer.Settings;
using Grayjay.ClientServer.States;

using PocLogger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.Cli.Host;

/// <summary>
/// Boots Grayjay's upstream <see cref="StateApp"/> + <see cref="GrayjayServer"/>
/// in headless mode and exposes the resulting loopback API endpoint.
///
/// This is the headless equivalent of <c>Grayjay.Desktop.CEF/Program.cs</c> minus
/// the CEF window. Everything else (plugins, settings, SQLite, encrypted auth) is
/// upstream code executing in-process.
/// </summary>
public sealed class GrayjayHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Task _serverTask;

    public GrayjayServer Server { get; }
    public string BaseUrl { get; }
    public string? Token { get; }

    private GrayjayHost(GrayjayServer server, string baseUrl, string? token, CancellationTokenSource cts, Task serverTask)
    {
        Server = server;
        BaseUrl = baseUrl;
        Token = token;
        _cts = cts;
        _serverTask = serverTask;
    }

    public static async Task<GrayjayHost> StartAsync(GrayjayHostOptions options, CancellationToken cancellationToken = default)
    {
        GrayjayLogging.Initialize();

        // Upstream "DEV" marker enables the developer/embedded-source plugin.
        GrayjayDevSettings.Instance.DeveloperMode = File.Exists(Path.Combine(Directories.Base, "DEV"));

        // Initialise plugins, database, encryption provider, subscription cache, etc.
        await StateApp.Startup().ConfigureAwait(false);

        var cts = new CancellationTokenSource();
        var server = new GrayjayServer(
            options.WindowProvider,
            isHeadlessMode: true,
            isServerMode: options.ServerMode,
            tokenSecurity: options.TokenSecurity);

        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.RunServerAsync(options.ProxyUrl, cts.Token).ConfigureAwait(false);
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

        return new GrayjayHost(server, server.BaseUrl!, token, cts, serverTask);
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { /* ignore */ }
        await Task.WhenAny(_serverTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
    }
}

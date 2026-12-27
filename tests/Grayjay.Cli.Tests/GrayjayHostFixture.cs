using Grayjay.Cli.Client;
using Grayjay.Cli.Host;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// One real Grayjay server for the whole suite. A Grayjay process can only be bootstrapped
/// once (upstream <c>StateApp.Startup</c> throws "Connection already set" on a second boot),
/// so every test that needs a live server shares this one.
/// </summary>
public sealed class GrayjayHostFixture : IAsyncLifetime
{
    /// <summary>Fixed so the explicit-token branch is deterministic and asserted.</summary>
    public const string FixedToken = "cli-fixed-test-token";

    public GrayjayHost Host { get; private set; } = null!;

    public GrayjayApiClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Host = await GrayjayHost.StartAsync(new GrayjayHostOptions
        {
            TokenSecurity = true,
            Token = FixedToken
            // WindowProvider stays null: the host must not open a browser by itself.
        });

        Client = new GrayjayApiClient(Host.BaseUrl, Host.Token);
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();

        using var probe = new GrayjayApiClient(Host.BaseUrl, Host.Token);
        await Host.DisposeAsync();

        // GrayjayHost.DisposeAsync must actually stop the listener, not just cancel a task.
        var stopped = false;
        for (var attempt = 0; attempt < 25 && !stopped; attempt++)
        {
            try
            {
                await probe.GetAsync("Sources/Sources");
                await Task.Delay(200);
            }
            catch
            {
                stopped = true;
            }
        }

        Assert.True(stopped, "GrayjayHost.DisposeAsync left the API listener accepting requests.");
    }
}

[CollectionDefinition("grayjay-host")]
public sealed class GrayjayHostCollection : ICollectionFixture<GrayjayHostFixture>
{
}

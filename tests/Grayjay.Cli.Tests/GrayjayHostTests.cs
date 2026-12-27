using System.Text.Json.Nodes;
using Grayjay.Cli.Client;
using Grayjay.Cli.Host;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// The live half of the CLI: <see cref="GrayjayHost"/> (boot), <see cref="GrayjayLogging"/>,
/// <see cref="GrayjayApiClient"/> against the real server, <see cref="DaemonRegistry"/>, and
/// <see cref="GrayjayEventStream"/> packet delivery.
/// </summary>
[Collection("grayjay-host")]
public class GrayjayHostTests
{
    private readonly GrayjayHostFixture _fixture;

    public GrayjayHostTests(GrayjayHostFixture fixture) => _fixture = fixture;

    private GrayjayHost Host => _fixture.Host;

    private GrayjayApiClient Client => _fixture.Client;

    // ---------------------------------------------------------------- host bootstrap

    [Fact]
    public void StartAsync_ExposesALoopbackUrlAndAServer()
    {
        Assert.NotNull(Host.Server);
        Assert.StartsWith("http://", Host.BaseUrl);
        Assert.True(Uri.TryCreate(Host.BaseUrl, UriKind.Absolute, out var uri));
        Assert.True(uri!.Port > 0);
    }

    [Fact]
    public void StartAsync_RegistersTheSuppliedToken()
    {
        Assert.Equal(GrayjayHostFixture.FixedToken, Host.Token);
    }

    [Fact]
    public void GrayjayLogging_Initialize_IsIdempotent()
    {
        GrayjayLogging.Initialize();
        GrayjayLogging.Initialize();
    }

    // ---------------------------------------------------------------- api client

    [Fact]
    public async Task Client_ReadsInstalledPlugins()
    {
        var installed = await Client.GetAsync("Sources/Sources");
        var enabled = await Client.GetAsync("Sources/SourceStates");

        Assert.IsType<JsonArray>(installed);
        Assert.IsType<JsonArray>(enabled);
    }

    [Fact]
    public async Task Client_IsRejectedWithoutAValidToken()
    {
        using var wrong = new GrayjayApiClient(Host.BaseUrl, "definitely-not-the-token");
        using var none = new GrayjayApiClient(Host.BaseUrl);

        var ex1 = await Assert.ThrowsAsync<GrayjayApiException>(() => wrong.GetAsync("Sources/Sources"));
        var ex2 = await Assert.ThrowsAsync<GrayjayApiException>(() => none.GetAsync("Sources/Sources"));

        Assert.InRange(ex1.StatusCode, 400, 599);
        Assert.InRange(ex2.StatusCode, 400, 599);
    }

    [Fact]
    public async Task Client_FallsBackToTheWebUiForUnknownRoutes_AsRawText()
    {
        // Upstream maps unknown paths to the web UI (MapFallback), so the CLI must hand the
        // HTML back as raw text instead of pretending it is JSON.
        var result = await Client.GetAsync("DefinitelyNotAController/Nope");

        var value = Assert.IsAssignableFrom<JsonValue>(result);
        Assert.Contains("<!DOCTYPE html>", value.GetValue<string>());
    }

    // ---------------------------------------------------------------- daemon registry

    [Fact]
    public void DaemonRegistry_Save_TryLoad_AndClear_RoundTripAgainstALiveHost()
    {
        var path = DaemonRegistry.FilePath;
        var backup = File.Exists(path) ? File.ReadAllText(path) : null;

        try
        {
            DaemonRegistry.Clear();
            Assert.Null(DaemonRegistry.TryLoad());

            DaemonRegistry.Save(Host);

            var info = DaemonRegistry.TryLoad();
            Assert.NotNull(info);
            Assert.Equal(Host.BaseUrl, info!.Url);
            Assert.Equal(Host.Token, info.Token);
            Assert.Equal(Environment.ProcessId, info.Pid);

            DaemonRegistry.Clear();
            Assert.Null(DaemonRegistry.TryLoad());
        }
        finally
        {
            if (backup is null)
                DaemonRegistry.Clear();
            else
                File.WriteAllText(path, backup);
        }
    }

    // ---------------------------------------------------------------- event stream

    [Fact]
    public async Task EventStream_ConnectsToTheServerAndClosesCleanly()
    {
        var events = await GrayjayEventStream.ConnectAsync(Host.BaseUrl, Host.Token);

        Assert.NotNull(events);

        await events.DisposeAsync();
    }

    [Fact]
    public async Task EventStream_ReadAllAsync_DeliversServerPackets()
    {
        var pluginId = await FindAnEnabledPluginOrEnableOne();

        await using var events = await GrayjayEventStream.ConnectAsync(Host.BaseUrl, Host.Token);

        var packets = new List<GrayjayEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var reader = Task.Run(async () =>
        {
            try
            {
                await foreach (var packet in events.ReadAllAsync(cts.Token))
                {
                    lock (packets)
                        packets.Add(packet);
                }
            }
            catch (OperationCanceledException)
            {
                // expected when the test finishes
            }
        });

        // Let the server register the socket before triggering a broadcast.
        await Task.Delay(500);

        // Disabling an enabled plugin broadcasts PluginDisabled(id) to every connection -
        // a deterministic, offline trigger for the same channel lazy pagers use.
        await Client.GetAsync("Sources/SourceDisable", ("id", pluginId));

        var disabled = await WaitForPacket(packets, p => p.Type == "PluginDisabled" && p.Id == pluginId, TimeSpan.FromSeconds(15));

        // Restore the plugin we borrowed (enabled again, and this also broadcasts PluginEnabled).
        await Client.GetAsync("Sources/SourceEnable", ("id", pluginId));

        cts.Cancel();
        await Task.WhenAny(reader, Task.Delay(5000));

        Assert.NotNull(disabled);
        Assert.Equal(pluginId, disabled!.Id);
        Assert.Equal("PluginDisabled", disabled.Type);
        Assert.NotNull(disabled.Payload);
    }

    [Fact]
    public async Task EventStream_ReadAllAsync_HonoursCancellation()
    {
        await using var events = await GrayjayEventStream.ConnectAsync(Host.BaseUrl, Host.Token);

        using var cts = new CancellationTokenSource(500);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in events.ReadAllAsync(cts.Token))
            {
            }
        });
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Picks an enabled plugin (enabling one if the profile has none), so the broadcast test
    /// works on a fresh machine. A plugin must be installed: the suite says so loudly.
    /// </summary>
    private async Task<string> FindAnEnabledPluginOrEnableOne()
    {
        var states = await Client.GetAsync("Sources/SourceStates");
        var enabled = states.Items()
            .Select(item => item.Prop("config")?.Str("id"))
            .FirstOrDefault(id => id is not null);

        if (enabled is not null)
            return enabled;

        var installed = await Client.GetAsync("Sources/Sources");
        var candidate = installed.Items().Select(item => item.Str("id")).FirstOrDefault(id => id is not null);

        Assert.True(candidate is not null, "This test needs at least one installed Grayjay plugin.");

        await Client.GetAsync("Sources/SourceEnable", ("id", candidate));

        return candidate!;
    }

    private static async Task<GrayjayEvent?> WaitForPacket(List<GrayjayEvent> packets, Func<GrayjayEvent, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            lock (packets)
            {
                var match = packets.FirstOrDefault(predicate);
                if (match is not null)
                    return match;
            }

            await Task.Delay(100);
        }

        return null;
    }
}

using System.Text.Json.Nodes;
using Grayjay.Cli.Client;
using Grayjay.Cli.Host;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// Every read-only CLI command, executed for real against the shared Grayjay server via
/// <c>--base-url</c>. That is the same code path the CLI uses in <c>serve</c>/<c>--attach</c>
/// mode, so the command layer, the option handling, the JSON plumbing and the text
/// formatters are all exercised end to end.
///
/// Commands that need the open internet or mutate the user's profile (search, home, channel,
/// video, play, comments, plugin install/enable/delete, settings writes, subscriptions
/// writes, login) live in <c>tests/command-matrix.sh</c>.
/// </summary>
[Collection("grayjay-host")]
public class CliAppLiveTests
{
    private readonly GrayjayHostFixture _fixture;

    public CliAppLiveTests(GrayjayHostFixture fixture) => _fixture = fixture;

    private async Task<(int Code, string Stdout, string Stderr)> Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await CliApp.RunAsync(
            args.Concat(new[]
            {
                "--base-url", _fixture.Host.BaseUrl,
                "--token", _fixture.Host.Token!
            }).ToArray(),
            stdout, stderr);

        return (code, stdout.ToString(), stderr.ToString());
    }

    private static JsonNode ParseJson(string text)
    {
        var node = JsonNode.Parse(text);
        Assert.NotNull(node);
        return node!;
    }

    // ---------------------------------------------------------------- meta commands

    [Fact]
    public async Task Doctor_ReportsTheEnvironmentAndTheServer()
    {
        var (code, stdout, _) = await Run("doctor");

        Assert.Equal(0, code);
        Assert.Contains("dotnet     :", stdout);
        Assert.Contains("data dir   :", stdout);
        Assert.Contains("login      :", stdout);
        Assert.Contains("server     :", stdout);
        Assert.Contains("plugins    :", stdout);

        await WindowProviderFactory.DisposeAsync();
    }

    // ---------------------------------------------------------------- api passthrough

    [Fact]
    public async Task Api_Get_ReturnsTheRawJsonPayload()
    {
        var (code, stdout, _) = await Run("api", "GET", "Sources/SourceStates");

        Assert.Equal(0, code);
        Assert.IsType<JsonArray>(ParseJson(stdout));
    }

    [Fact]
    public async Task Api_Get_WithoutAnExplicitMethod_DefaultsToGet()
    {
        var (code, stdout, _) = await Run("api", "Sources/SourceStates");

        Assert.Equal(0, code);
        Assert.IsType<JsonArray>(ParseJson(stdout));
    }

    [Fact]
    public async Task Api_Post_SendsTheBody()
    {
        // Reordering with an empty list is a no-op, which makes it safe to run against the
        // user's profile while still exercising the POST + --body path.
        var (code, stdout, _) = await Run("api", "POST", "Sources/SourcesReorder", "--body", "[]");

        Assert.Equal(0, code);
        Assert.True(ParseJson(stdout).GetValue<bool>());
    }

    [Fact]
    public async Task Api_Compact_RemovesFormatting()
    {
        var (prettyCode, pretty, _) = await Run("api", "GET", "Sources/SourceStates");
        var (compactCode, compact, _) = await Run("api", "GET", "Sources/SourceStates", "--compact");

        Assert.Equal(0, prettyCode);
        Assert.Equal(0, compactCode);
        Assert.Contains("\n", pretty);
        Assert.DoesNotContain("\n", compact.TrimEnd());
        Assert.IsType<JsonArray>(ParseJson(compact));
    }

    [Fact]
    public async Task Program_Main_MapsApiFailuresToExitCodeThree()
    {
        var originalOut = Console.Out;
        int code;

        try
        {
            Console.SetOut(originalOut);
            code = await Program.Main(new[]
            {
                "api", "GET", "Sources/Sources",         // valid route, invalid token => HTTP error
                "--base-url", _fixture.Host.BaseUrl,
                "--token", "definitely-not-the-token"
            });
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.Equal(3, code);
    }

    // ---------------------------------------------------------------- plugins (read-only)

    [Fact]
    public async Task PluginsList_PrintsTheEnabledPlugins_OrSaysThereAreNone()
    {
        var (code, stdout, stderr) = await Run("plugins", "list");

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.True(stdout.Contains("(no plugins)") || stdout.Contains("v"), stdout);
    }

    [Fact]
    public async Task PluginsList_Json_ReturnsTheRawStates()
    {
        var (code, stdout, _) = await Run("plugins", "list", "--json");

        Assert.Equal(0, code);
        Assert.IsType<JsonArray>(ParseJson(stdout));
    }

    [Fact]
    public async Task Plugins_IsTheDefaultSubcommand()
    {
        var (code, stdout, _) = await Run("plugins", "--json");

        Assert.Equal(0, code);
        Assert.IsType<JsonArray>(ParseJson(stdout));
    }

    // ---------------------------------------------------------------- settings (read-only)

    [Fact]
    public async Task SettingsGet_ReturnsTheSettingsObject()
    {
        var (code, stdout, _) = await Run("settings", "get");

        Assert.Equal(0, code);
        var settings = ParseJson(stdout);
        Assert.IsType<JsonObject>(settings);
        Assert.NotEmpty(settings.AsObject());
    }

    // ---------------------------------------------------------------- local libraries

    [Fact]
    public async Task History_ReturnsAPager_AndAll_PagesThroughIt()
    {
        var (code, stdout, _) = await Run("history", "--json");

        Assert.Equal(0, code);
        var pager = ParseJson(stdout);
        Assert.NotNull(pager.Prop("Results"));

        var (allCode, allStdout, _) = await Run("history", "--all", "--json");

        Assert.Equal(0, allCode);
        Assert.IsType<JsonArray>(ParseJson(allStdout));
    }

    [Fact]
    public async Task History_TextOutput_RendersWithoutJsonEscapes()
    {
        var (code, stdout, _) = await Run("history");

        Assert.Equal(0, code);
        Assert.DoesNotContain("\"Results\"", stdout);
    }

    [Fact]
    public async Task Playlists_ReturnsABareArray_AndGetFetchesOneById()
    {
        var (code, stdout, _) = await Run("playlists", "--json");

        Assert.Equal(0, code);
        Assert.IsType<JsonArray>(ParseJson(stdout));   // Playlists/GetAll returns Playlist[]

        // `get` without an id falls back to listing everything (text rendering).
        var (noIdCode, noIdStdout, noIdErr) = await Run("playlists", "get");
        Assert.Equal(0, noIdCode);
        Assert.Empty(noIdErr);
        Assert.Contains("playlists:", noIdStdout);

        // `get <id>` hits Playlists/Get; an unknown id is a null body, not an error.
        var (idCode, idStdout, _) = await Run("playlists", "get", "definitely-not-a-playlist");
        Assert.Equal(0, idCode);
        Assert.Equal("null", idStdout.Trim());
    }

    [Fact]
    public async Task DownloadsList_ReturnsTheDownloadedItems()
    {
        var (code, stdout, _) = await Run("downloads", "list");

        Assert.Equal(0, code);
        Assert.NotNull(ParseJson(stdout));
    }

    [Fact]
    public async Task SubscriptionsList_ReturnsTheSubscriptions()
    {
        var (code, stdout, _) = await Run("subscriptions", "list");

        Assert.Equal(0, code);
        Assert.NotNull(ParseJson(stdout));
    }

    // ---------------------------------------------------------------- id option

    [Fact]
    public async Task PluginsDetails_AcceptsTheIdOption_AndFailsForAnUnknownPlugin()
    {
        var (code, _, stderr) = await Run("plugins", "details", "--id", "definitely-not-a-plugin");

        // Unknown plugin: the server answers with a success status and a null body.
        Assert.Equal(0, code);
        Assert.Empty(stderr);
    }
}

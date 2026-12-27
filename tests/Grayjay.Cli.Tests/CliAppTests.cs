using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="CliApp.RunAsync"/> argument handling: exit codes and usage text for every
/// command's error path, plus the commands that need no server at all.
///
/// These run against <c>--base-url http://127.0.0.1:1</c> so the CLI validates arguments
/// without booting the whole engine (and without any network access): every case here must
/// return before the first HTTP request. Real requests are covered by
/// <see cref="CliAppLiveTests"/>.
/// </summary>
public class CliAppTests
{
    private const string OfflineServer = "http://127.0.0.1:1";

    private static async Task<(int Code, string Stdout, string Stderr)> Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await CliApp.RunAsync(args, stdout, stderr);

        return (code, stdout.ToString(), stderr.ToString());
    }

    private static Task<(int Code, string Stdout, string Stderr)> RunOffline(params string[] args)
        => Run(args.Concat(new[] { "--base-url", OfflineServer }).ToArray());

    // ---------------------------------------------------------------- help / version

    [Fact]
    public async Task NoArguments_PrintsUsageToStderr_AndFails()
    {
        var (code, stdout, stderr) = await Run();

        Assert.Equal(1, code);
        Assert.Empty(stdout);
        Assert.Contains("Usage: grayjay-cli", stderr);
    }

    [Theory]
    [InlineData("help")]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Help_PrintsUsageToStdout_AndSucceeds(string command)
    {
        var (code, stdout, stderr) = await Run(command);

        Assert.Equal(0, code);
        Assert.Contains("Usage: grayjay-cli", stdout);
        Assert.Contains("serve", stdout);
        Assert.Empty(stderr);
    }

    [Theory]
    [InlineData("download", "--manifest")]
    [InlineData("plugins", "install-official")]
    [InlineData("login", "GRAYJAY_CLI_BROWSER_HEADLESS")]
    [InlineData("channel", "--content")]
    [InlineData("downloads", "downloads active")]
    public async Task Help_ForOneCommand_PrintsThatCommandsParameters(string command, string expected)
    {
        var (code, stdout, stderr) = await Run("help", command);

        Assert.Equal(0, code);
        Assert.Contains($"grayjay-cli {command}", stdout);
        Assert.Contains(expected, stdout);
        Assert.Contains("Global options apply here too", stdout);
        Assert.DoesNotContain("Usage: grayjay-cli <command> [options]", stdout);
        Assert.Empty(stderr);
    }

    [Fact]
    public async Task HelpFlag_AfterACommand_PrintsThatCommandsParameters()
    {
        var (code, stdout, stderr) = await Run("download", "--help");

        Assert.Equal(0, code);
        Assert.Contains("--manifest", stdout);
        Assert.DoesNotContain("Usage: grayjay-cli <command> [options]", stdout);
        Assert.Empty(stderr);
    }

    [Fact]
    public async Task Help_DocumentsTheNoTokenFlag()
    {
        var (code, stdout, stderr) = await Run("help");

        Assert.Equal(0, code);
        Assert.Contains("--no-token", stdout);
        Assert.Empty(stderr);
    }

    [Fact]
    public async Task Help_ForAnUnknownCommand_FailsWithUsage()
    {
        var (code, stdout, stderr) = await Run("help", "nosuchcommand");

        Assert.Equal(1, code);
        Assert.Empty(stdout);
        Assert.Contains("unknown command: nosuchcommand", stderr);
        Assert.Contains("Usage: grayjay-cli", stderr);
    }

    /// <summary>
    /// Every command the dispatcher can run has to be listed, so `help` never falls behind the
    /// switch it documents.
    /// </summary>
    [Fact]
    public async Task Help_ListsEveryCommand()
    {
        var (code, stdout, _) = await Run("help");

        Assert.Equal(0, code);
        foreach (var command in new[]
                 {
                     "help", "version", "doctor", "serve", "api", "plugins", "login", "logout",
                     "settings", "search", "home", "channel", "video", "post", "play", "comments",
                     "subscriptions", "history", "playlists", "download", "downloads",
                 })
        {
            Assert.Contains($"\n  {command}", stdout);
        }
    }

    [Fact]
    public async Task Version_ReportsBinaryUpstreamVersionAndDataDirectory()
    {
        var (code, stdout, stderr) = await Run("version");

        Assert.Equal(0, code);
        Assert.Contains($"grayjay-cli {CliApp.CliVersion}", stdout);
        Assert.Contains("grayjay upstream version code:", stdout);
        Assert.Contains("data directory:", stdout);
        Assert.Empty(stderr);
    }

    // ---------------------------------------------------------------- routing errors

    [Fact]
    public async Task UnknownCommand_FailsWithUsage()
    {
        var (code, _, stderr) = await RunOffline("frobnicate");

        Assert.Equal(1, code);
        Assert.Contains("unknown command: frobnicate", stderr);
        Assert.Contains("Usage: grayjay-cli", stderr);
    }

    [Fact]
    public async Task Api_WithoutAPath_Fails()
    {
        var (code, _, stderr) = await RunOffline("api");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli api", stderr);
    }

    // ---------------------------------------------------------------- per-command usage

    [Fact]
    public async Task Search_WithoutAQuery_Fails()
    {
        var (code, _, stderr) = await RunOffline("search");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli search", stderr);
    }

    [Theory]
    [InlineData("channel")]
    [InlineData("video")]
    [InlineData("post")]
    [InlineData("play")]
    [InlineData("comments")]
    public async Task UrlCommands_WithoutAUrl_Fail(string command)
    {
        var (code, _, stderr) = await RunOffline(command);

        Assert.Equal(1, code);
        Assert.Contains($"usage: grayjay-cli {command} <url>", stderr);
    }

    [Fact]
    public async Task Downloads_WithAnUnknownSubcommand_Fails()
    {
        var (code, _, stderr) = await RunOffline("downloads", "everything");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli downloads", stderr);
    }

    [Fact]
    public async Task Subscriptions_WithAnUnknownSubcommand_Fails()
    {
        var (code, _, stderr) = await RunOffline("subscriptions", "frobnicate");

        Assert.Equal(1, code);
        Assert.Contains("unknown subscriptions subcommand: frobnicate", stderr);
    }

    [Theory]
    [InlineData("subscribe")]
    [InlineData("unsubscribe")]
    public async Task Subscriptions_WithoutAChannelUrl_Fail(string sub)
    {
        var (code, _, stderr) = await RunOffline("subscriptions", sub);

        Assert.Equal(1, code);
        Assert.Contains($"usage: grayjay-cli subscriptions {sub} <channel-url>", stderr);
    }

    [Fact]
    public async Task Login_WithoutAPluginId_Fails()
    {
        var (code, _, stderr) = await RunOffline("login");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli login <plugin-id>", stderr);
    }

    [Fact]
    public async Task Logout_WithoutAPluginId_Fails()
    {
        var (code, _, stderr) = await RunOffline("logout");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli logout <plugin-id>", stderr);
    }

    // ---------------------------------------------------------------- plugins

    [Theory]
    [InlineData("details", "plugins details <id>")]
    [InlineData("enable", "plugins enable <id>")]
    [InlineData("disable", "plugins disable <id>")]
    [InlineData("delete", "plugins delete <id>")]
    [InlineData("uninstall", "plugins delete <id>")]
    public async Task PluginsIdSubcommands_WithoutAnId_Fail(string sub, string expectedUsage)
    {
        var (code, _, stderr) = await RunOffline("plugins", sub);

        Assert.Equal(1, code);
        Assert.Contains($"usage: grayjay-cli {expectedUsage}", stderr);
    }

    [Fact]
    public async Task PluginsInstall_WithoutAUrl_Fails()
    {
        var (code, _, stderr) = await RunOffline("plugins", "install");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli plugins install <plugin-url>", stderr);
    }

    [Fact]
    public async Task PluginsInstallOfficial_WithoutIds_Fails()
    {
        var (code, _, stderr) = await RunOffline("plugins", "install-official");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli plugins install-official", stderr);
    }

    [Fact]
    public async Task Plugins_WithAnUnknownSubcommand_Fails()
    {
        var (code, _, stderr) = await RunOffline("plugins", "frobnicate");

        Assert.Equal(1, code);
        Assert.Contains("unknown plugins subcommand: frobnicate", stderr);
    }

    // ---------------------------------------------------------------- settings

    [Fact]
    public async Task SettingsSet_WithoutAValue_Fails()
    {
        var (code, _, stderr) = await RunOffline("settings", "set", "someKey");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli settings set <key> <value>", stderr);
    }

    [Fact]
    public async Task SettingsSourceSet_WithoutAllArguments_Fails()
    {
        var (code, _, stderr) = await RunOffline("settings", "source-set", "plugin-id", "key");

        Assert.Equal(1, code);
        Assert.Contains("usage: grayjay-cli settings source-set <id> <key> <value>", stderr);
    }

    [Fact]
    public async Task Settings_WithAnUnknownSubcommand_Fails()
    {
        var (code, _, stderr) = await RunOffline("settings", "frobnicate");

        Assert.Equal(1, code);
        Assert.Contains("unknown settings subcommand: frobnicate", stderr);
    }

    // ---------------------------------------------------------------- program entry point

    [Fact]
    public async Task Program_Main_KeepsResultsOnStdout_AndReturnsZero()
    {
        var originalOut = Console.Out;
        var captured = new StringWriter();
        int code;

        try
        {
            Console.SetOut(captured);
            code = await Program.Main(new[] { "version" });
        }
        finally
        {
            // Main redirects Console.Out to stderr for the rest of the process; undo that.
            Console.SetOut(originalOut);
        }

        Assert.Equal(0, code);
        Assert.Contains($"grayjay-cli {CliApp.CliVersion}", captured.ToString());
    }

    [Fact]
    public async Task Program_Main_ReturnsOne_ForAnUnknownCommand()
    {
        var originalOut = Console.Out;
        int code;

        try
        {
            Console.SetOut(originalOut);
            code = await Program.Main(new[] { "frobnicate", "--base-url", OfflineServer });
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.Equal(1, code);
    }

    [Fact]
    public async Task Program_Main_MapsProtocolErrorsToExitOne_WithoutTheStackTrace()
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var capturedErr = new StringWriter();
        int code;

        try
        {
            Console.SetOut(capturedErr);
            Console.SetError(capturedErr);
            // An unparseable server URL makes the HTTP request construction throw synchronously.
            code = await Program.Main(new[] { "api", "GET", "Sources/SourceStates", "--base-url", "http://[" });
        }
        finally
        {
            Console.SetError(originalErr);
            Console.SetOut(originalOut);
        }

        Assert.Equal(1, code);
        Assert.Contains("error:", capturedErr.ToString());
        Assert.DoesNotContain("System.UriFormatException", capturedErr.ToString());
    }

    [Fact]
    public async Task Program_Main_WithDebugEnv_PrintsTheExceptionDetail()
    {
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalDebug = Environment.GetEnvironmentVariable("GRAYJAY_CLI_DEBUG");
        var capturedErr = new StringWriter();
        int code;

        try
        {
            Console.SetOut(capturedErr);
            Console.SetError(capturedErr);
            Environment.SetEnvironmentVariable("GRAYJAY_CLI_DEBUG", "1");
            code = await Program.Main(new[] { "api", "GET", "Sources/SourceStates", "--base-url", "http://[" });
        }
        finally
        {
            Environment.SetEnvironmentVariable("GRAYJAY_CLI_DEBUG", originalDebug);
            Console.SetError(originalErr);
            Console.SetOut(originalOut);
        }

        Assert.Equal(1, code);
        Assert.Contains("System.UriFormatException", capturedErr.ToString());
    }
}

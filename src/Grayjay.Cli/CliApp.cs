using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Grayjay.Cli.Client;
using Grayjay.Cli.Host;
using Grayjay.ClientServer.Constants;
using Grayjay.ClientServer.States;

namespace Grayjay.Cli;

public static class CliApp
{
    public const string CliVersion = "0.1.0";

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var opt = ParsedOptions.Parse(args);

        // Before the command switch, and so before any command can read Grayjay's settings.
        // Reading them builds upstream's bootstrap logger, which writes at Verbose regardless of
        // the setting, and commands that never boot the host (version) would otherwise print its
        // startup entries on a plain run.
        GrayjayLogging.InstallConsoleGate(opt.Bool("verbose"));

        // `--help` is a global flag, not a usage error: print to stdout and succeed, exactly
        // like the `help` command does. Placed after a command (`download --help`) it prints
        // that command's parameters instead of the whole list.
        if (opt.Bool("help"))
        {
            var asked = opt.Positional.FirstOrDefault();
            if (asked is null || !PrintCommandUsage(stdout, asked))
                PrintUsage(stdout);
            return 0;
        }

        if (opt.Positional.Count == 0)
        {
            PrintUsage(stderr);
            return 1;
        }

        var command = opt.Positional[0].ToLowerInvariant();
        var rest = opt.Positional.Skip(1).ToList();

        switch (command)
        {
            case "help":
            case "-h":
            case "--help":
                if (rest.Count > 0)
                {
                    // A name that is not a command is a typo, not a request for the whole list.
                    if (!PrintCommandUsage(stdout, rest[0]))
                    {
                        stderr.WriteLine($"unknown command: {rest[0]}");
                        PrintUsage(stderr);
                        return 1;
                    }

                    return 0;
                }

                PrintUsage(stdout);
                return 0;
            case "version":
                return Version(stdout);
            case "doctor":
                return await DoctorAsync(opt, stdout);
            case "serve":
                return await ServeAsync(opt, stdout, stderr);
            case "api":
                return await ApiAsync(opt, rest, stdout, stderr);
            default:
                return await DataCommandAsync(command, rest, opt, stdout, stderr);
        }
    }

    // ---------------------------------------------------------------- infrastructure

    private static bool Pretty(ParsedOptions opt) => !opt.Bool("compact");

    private static void Emit(TextWriter writer, JsonNode? node, ParsedOptions opt)
        => writer.WriteLine(node is null ? "null" : node.ToJsonString(Pretty(opt) ? PrettyJson : CompactJson));

    private static void EmitObject(TextWriter writer, object value, ParsedOptions opt)
        => writer.WriteLine(JsonSerializer.Serialize(value, Pretty(opt) ? PrettyJson : CompactJson));

    /// <summary>
    /// Routes a command either to an explicitly supplied server (<c>--base-url</c>), a running
    /// daemon (<c>--attach</c>), or a freshly booted in-process headless host.
    /// </summary>
    private static async Task<int> WithClientAsync(ParsedOptions opt, Func<GrayjayApiClient, Task<int>> body)
    {
        var windowId = opt.Value("window-id") ?? "cli";

        if (opt.Value("base-url") is { Length: > 0 } explicitUrl)
        {
            using var client = new GrayjayApiClient(explicitUrl, opt.Value("token"), windowId);
            return await body(client);
        }

        if (opt.Bool("attach"))
        {
            var daemon = DaemonRegistry.TryLoad()
                ?? throw new InvalidOperationException("No running daemon found. Start one with: grayjay-cli serve");
            using var client = new GrayjayApiClient(daemon.Url, daemon.Token, windowId);
            return await body(client);
        }

        await using var host = await GrayjayHost.StartAsync(new GrayjayHostOptions
        {
            ServerMode = opt.Bool("server"),
            TokenSecurity = !opt.Bool("no-token"),
            WindowProvider = WindowProviderFactory.TryCreate(),
            Token = opt.Value("token"),
            Verbose = opt.Bool("verbose")
        });

        using var local = new GrayjayApiClient(host.BaseUrl, host.Token, windowId);
        try
        {
            return await body(local);
        }
        finally
        {
            // The login provider owns a browser process; it must not outlive the command.
            await WindowProviderFactory.DisposeAsync();
        }
    }

    private static async Task<JsonArray> CollectAllAsync(GrayjayApiClient client, JsonNode? first, string nextPagePath, int maxPages = 25)
    {
        var all = new JsonArray();
        foreach (var item in first.Items())
            all.Add(item?.DeepClone());

        var current = first;
        var pages = 1;
        while (current.HasMore() && pages < maxPages)
        {
            current = await client.GetAsync(nextPagePath);
            foreach (var item in current.Items())
                all.Add(item?.DeepClone());
            pages++;
        }

        return all;
    }

    // ---------------------------------------------------------------- simple commands

    private static int Version(TextWriter stdout)
    {
        stdout.WriteLine($"grayjay-cli {CliVersion}");
        stdout.WriteLine($"grayjay upstream version code: {StateApp.VersionCode}");
        stdout.WriteLine($"data directory: {Directories.Base}");
        return 0;
    }

    private static async Task<int> DoctorAsync(ParsedOptions opt, TextWriter stdout)
    {
        stdout.WriteLine($"dotnet     : {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        stdout.WriteLine($"os         : {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture})");
        stdout.WriteLine($"data dir   : {Directories.Base} (exists={Directory.Exists(Directories.Base)})");
        stdout.WriteLine($"log file   : {Path.Combine(Directories.Base, "log.txt")}");
        stdout.WriteLine($"login      : {(WindowProviderFactory.TryCreate() is not null ? "Playwright window provider available" : "no window provider - plugin login/captcha unavailable")}");

        var sw = Stopwatch.StartNew();
        await WithClientAsync(opt, async client =>
        {
            var states = await client.GetAsync("Sources/SourceStates");
            sw.Stop();
            stdout.WriteLine($"server     : {client.BaseUrl} (booted in {sw.ElapsedMilliseconds} ms)");
            stdout.WriteLine($"plugins    : {states.Items().Count} installed");
            return 0;
        });

        return 0;
    }

    private static async Task<int> ServeAsync(ParsedOptions opt, TextWriter stdout, TextWriter stderr)
    {
        var tokenSecurity = !opt.Bool("no-token");

        // Without the token any client that reaches the port drives the whole API: fine for a
        // loopback server only this user can reach, not for one bound to every interface.
        if (!tokenSecurity && opt.Bool("server"))
            stderr.WriteLine("warning: --no-token with --server exposes the untoken'd API on every interface");

        await using var host = await GrayjayHost.StartAsync(new GrayjayHostOptions
        {
            ServerMode = opt.Bool("server"),
            TokenSecurity = tokenSecurity,
            WindowProvider = WindowProviderFactory.TryCreate(),
            Token = opt.Value("token"),
            Verbose = opt.Bool("verbose")
        });

        DaemonRegistry.Save(host);

        EmitObject(stdout, new
        {
            url = host.BaseUrl,
            token = host.Token,
            pid = Environment.ProcessId,
            registry = DaemonRegistry.FilePath,
            note = tokenSecurity
                ? "one-shot commands can use --attach; other clients must send the _token header"
                : "token security is off: any client that can reach this port can use the API"
        }, opt);
        stdout.Flush();

        var shutdown = new TaskCompletionSource();

        // SIGTERM matters as much as Ctrl+C: `kill` (and container/systemd shutdown) must remove
        // the discovery file and close the login browser instead of leaving both behind.
        using var sigint = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGINT, ctx => { ctx.Cancel = true; shutdown.TrySetResult(); });
        using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; shutdown.TrySetResult(); });

        await shutdown.Task;
        DaemonRegistry.Clear();
        await WindowProviderFactory.DisposeAsync();
        return 0;
    }

    private static async Task<int> ApiAsync(ParsedOptions opt, List<string> rest, TextWriter stdout, TextWriter stderr)
    {
        if (rest.Count == 0)
        {
            stderr.WriteLine("usage: grayjay-cli api [METHOD] <path> [--body <json>]");
            return 1;
        }

        HttpMethod method;
        string path;

        if (IsHttpMethod(rest[0]) && rest.Count > 1)
        {
            method = new HttpMethod(rest[0].ToUpperInvariant());
            path = rest[1];
        }
        else
        {
            method = HttpMethod.Get;
            path = rest[0];
        }

        var body = opt.Value("body");
        var pretty = Pretty(opt);

        return await WithClientAsync(opt, async client =>
        {
            var result = await client.SendAsync(method, path, null, body);
            Emit(stdout, result, opt);
            return 0;
        });
    }

    private static bool IsHttpMethod(string value)
        => value.Equals("GET", StringComparison.OrdinalIgnoreCase)
           || value.Equals("POST", StringComparison.OrdinalIgnoreCase)
           || value.Equals("PUT", StringComparison.OrdinalIgnoreCase)
           || value.Equals("DELETE", StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- data commands

    private static async Task<int> DataCommandAsync(string command, List<string> rest, ParsedOptions opt, TextWriter stdout, TextWriter stderr)
    {
        var json = opt.Bool("json");
        var sub = rest.Count > 0 ? rest[0].ToLowerInvariant() : string.Empty;

        return await WithClientAsync(opt, async client =>
        {
            switch (command)
            {
                case "plugins":
                    return await PluginsAsync(client, sub, rest, opt, stdout, stderr);

                case "settings":
                    return await SettingsAsync(client, sub, rest, opt, stdout, stderr);

                case "search":
                {
                    var query = string.Join(' ', rest);
                    if (string.IsNullOrWhiteSpace(query))
                    {
                        stderr.WriteLine("usage: grayjay-cli search <query> [--type video|channel|playlist] [--all]");
                        return 1;
                    }

                    var type = opt.Value("type")?.ToLowerInvariant() switch
                    {
                        "channel" => 60,
                        "playlist" => 4,
                        "media" or "video" or null => 1,
                        _ => 1
                    };

                    var body = new JsonObject
                    {
                        ["type"] = type,
                        ["query"] = query,
                        ["filters"] = null,
                        ["excludePlugins"] = null
                    };

                    JsonNode? result;
                    await using (var events = await ConnectEventsAsync(client))
                    {
                        result = await client.PostAsync("Search/SearchLoadLazy", body.ToJsonString());
                        result = await ResolveLazyAsync(events, result, WaitMs(opt));
                    }

                    if (opt.Bool("all"))
                        Emit(stdout, await CollectAllAsync(client, result, "Search/SearchNextPage"), opt);
                    else if (json)
                        Emit(stdout, result, opt);
                    else
                        PrintContentList(stdout, "search results", result);
                    return 0;
                }

                case "home":
                {
                    JsonNode? result;
                    await using (var events = await ConnectEventsAsync(client))
                    {
                        result = await client.GetAsync("Home/HomeLoadLazy", ("initialPageSize", opt.Value("page-size") ?? "20"));
                        result = await ResolveLazyAsync(events, result, WaitMs(opt));
                    }

                    if (opt.Bool("all"))
                        Emit(stdout, await CollectAllAsync(client, result, "Home/HomeNextPage"), opt);
                    else if (json)
                        Emit(stdout, result, opt);
                    else
                        PrintContentList(stdout, "home", result);
                    return 0;
                }

                case "channel":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli channel <url> [--content] [--all]");
                        return 1;
                    }

                    // --content is the channel's own pager, and it takes the url itself, so the
                    // metadata call would be a second round trip for nothing.
                    if (opt.Bool("content"))
                    {
                        var content = await client.GetAsync("Channel/ChannelContentLoad", ("url", rest[0]));
                        if (opt.Bool("all"))
                            Emit(stdout, await CollectAllAsync(client, content, "Channel/ChannelContentNextPage"), opt);
                        else if (json)
                            Emit(stdout, content, opt);
                        else
                            PrintChannelContent(stdout, content);
                        return 0;
                    }

                    var result = await client.GetAsync("Channel/Channel", ("url", rest[0]));
                    if (json)
                        Emit(stdout, result, opt);
                    else
                        PrintChannel(stdout, result);
                    return 0;
                }

                case "video":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli video <url>");
                        return 1;
                    }

                    var requestId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var result = await client.GetAsync("Details/VideoLoad", ("url", rest[0]), ("requestId", requestId.ToString()));
                    if (json)
                        Emit(stdout, result, opt);
                    else
                        PrintVideo(stdout, result);
                    await client.GetAsync("Details/VideoClose", ("requestId", requestId.ToString()));
                    return 0;
                }

                case "post":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli post <url>");
                        return 1;
                    }

                    // PostLoad takes any content url and only keeps posts: a video or a channel
                    // comes back as "Unsupported content type [...]", which is the honest answer.
                    var result = await client.GetAsync("Details/PostLoad", ("url", rest[0]));
                    if (json)
                        Emit(stdout, result, opt);
                    else
                        PrintPost(stdout, result);
                    return 0;
                }

                case "play":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli play <url>");
                        return 1;
                    }

                    // SourceAuto resolves sources for the video currently loaded in this
                    // window state, so the video has to be loaded first. The url parameter is left
                    // off on purpose: upstream rejects any url that is not an exact string match
                    // for the loaded video's canonical Url, and plugins normalise what they are
                    // given, so echoing the raw input back fails with "Source selection is obsolete"
                    // even though the video itself loaded fine.
                    var requestId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await client.GetAsync("Details/VideoLoad", ("url", rest[0]), ("requestId", requestId.ToString()));
                    var result = await client.GetAsync("Details/SourceAuto");

                    if (json)
                    {
                        Emit(stdout, result, opt);
                    }
                    else
                    {
                        var raw = result.Str("Url");
                        stdout.WriteLine(raw is null ? "(no source returned)" : client.ResolveUrl(raw));
                        if (result.Str("Type") is { } t) stdout.WriteLine($"type: {t}");
                    }

                    await client.GetAsync("Details/VideoClose", ("requestId", requestId.ToString()));
                    return 0;
                }

                case "comments":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli comments <url> [--all]");
                        return 1;
                    }

                    // Comments come from the loaded video's details state, so load it first.
                    var requestId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await client.GetAsync("Details/VideoLoad", ("url", rest[0]), ("requestId", requestId.ToString()));

                    var first = await client.GetAsync("Details/CommentsLoad", ("url", rest[0]));
                    if (opt.Bool("all"))
                        Emit(stdout, await CollectAllAsync(client, first, "Details/CommentsNextPage"), opt);
                    else if (json)
                        Emit(stdout, first, opt);
                    else
                        PrintComments(stdout, first);

                    await client.GetAsync("Details/VideoClose", ("requestId", requestId.ToString()));
                    return 0;
                }

                case "subscriptions":
                    return await SubscriptionsAsync(client, sub, rest, opt, stdout, stderr);

                case "history":
                {
                    var first = await client.GetAsync("History/HistoryLoad");
                    if (opt.Bool("all"))
                        Emit(stdout, await CollectAllAsync(client, first, "History/HistoryNextPage"), opt);
                    else if (json)
                        Emit(stdout, first, opt);
                    else
                        PrintContentList(stdout, "history", first);
                    return 0;
                }

                case "playlists":
                {
                    if (sub == "get" && rest.Count > 1)
                    {
                        Emit(stdout, await client.GetAsync("Playlists/Get", ("id", rest[1])), opt);
                        return 0;
                    }

                    var result = await client.GetAsync("Playlists/GetAll");
                    if (json) Emit(stdout, result, opt);
                    else PrintContentList(stdout, "playlists", result);
                    return 0;
                }

                case "download":
                    return await DownloadAsync(client, rest, opt, json, stdout, stderr);

                case "downloads":
                {
                    if (sub == "sources" && rest.Count > 1)
                    {
                        Emit(stdout, await client.GetAsync("Download/LoadDownloadSources", ("url", rest[1])), opt);
                        return 0;
                    }
                    if (sub == "list")
                    {
                        Emit(stdout, await client.GetAsync("Download/GetDownloaded"), opt);
                        return 0;
                    }
                    if (sub == "active")
                    {
                        Emit(stdout, await client.GetAsync("Download/GetDownloading"), opt);
                        return 0;
                    }

                    stderr.WriteLine("usage: grayjay-cli downloads sources <url> | downloads list | downloads active");
                    return 1;
                }

                case "login":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli login <plugin-id>");
                        return 1;
                    }

                    var windowProvider = WindowProviderFactory.TryCreate();
                    if (windowProvider is null)
                    {
                        stderr.WriteLine("Plugin login needs the Grayjay.Cli.Login module (Playwright-backed window provider), which is not present in this build.");
                        stderr.WriteLine("Install it (dotnet build src/Grayjay.Cli.Login) and re-run. See docs/ARCHITECTURE.md.");
                        return 2;
                    }

                    var result = await client.GetAsync("Sources/SourceLogin", ("id", rest[0]));

                    // SourceLogin answers as soon as the browser window is open; the flow itself
                    // is still running and the captured auth is stored when that window closes.
                    // Confirm it landed before returning, or a one-shot CLI can exit first and
                    // silently drop the login.
                    var budgetMs = int.TryParse(opt.Value("wait"), out var loginWaitMs) && loginWaitMs > 0
                        ? loginWaitMs
                        : DefaultLoginWaitMs;

                    if (!await ConfirmLoginAsync(windowProvider, client, rest[0], budgetMs))
                    {
                        stderr.WriteLine($"login for {rest[0]} was not completed within {budgetMs} ms - no auth was stored");
                        Emit(stdout, JsonValue.Create(false), opt);
                        return 1;
                    }

                    Emit(stdout, result, opt);
                    return 0;
                }

                case "logout":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli logout <plugin-id>");
                        return 1;
                    }

                    var result = await client.GetAsync("Sources/SourceLogout", ("id", rest[0]));
                    Emit(stdout, result, opt);
                    return 0;
                }

                default:
                    stderr.WriteLine($"unknown command: {command}");
                    PrintUsage(stderr);
                    return 1;
            }
        });
    }

    private static async Task<int> PluginsAsync(GrayjayApiClient client, string sub, List<string> rest, ParsedOptions opt, TextWriter stdout, TextWriter stderr)
    {
        var json = opt.Bool("json");
        var id = rest.Count > 1 ? rest[1] : opt.Value("id");

        switch (sub)
        {
            case "" or "list":
            {
                var result = await client.GetAsync("Sources/SourceStates");
                if (json) Emit(stdout, result, opt);
                else PrintPluginList(stdout, result);
                return 0;
            }
            case "details":
            {
                if (id is null) { stderr.WriteLine("usage: grayjay-cli plugins details <id>"); return 1; }
                Emit(stdout, await client.GetAsync("Sources/SourceDetails", ("id", id)), opt);
                return 0;
            }
            case "enable":
            {
                if (id is null) { stderr.WriteLine("usage: grayjay-cli plugins enable <id>"); return 1; }
                Emit(stdout, await client.GetAsync("Sources/SourceEnable", ("id", id)), opt);
                return 0;
            }
            case "disable":
            {
                if (id is null) { stderr.WriteLine("usage: grayjay-cli plugins disable <id>"); return 1; }
                Emit(stdout, await client.GetAsync("Sources/SourceDisable", ("id", id)), opt);
                return 0;
            }
            case "delete" or "uninstall":
            {
                if (id is null) { stderr.WriteLine("usage: grayjay-cli plugins delete <id>"); return 1; }
                Emit(stdout, await client.GetAsync("Sources/SourceDelete", ("id", id)), opt);
                return 0;
            }
            case "install":
            {
                var url = rest.Count > 1 ? rest[1] : opt.Value("url");
                if (url is null) { stderr.WriteLine("usage: grayjay-cli plugins install <plugin-url>"); return 1; }
                var installed = await client.GetAsync("Sources/SourceInstall", ("url", url));
                Emit(stdout, installed, opt);
                if (!opt.Bool("no-enable") && installed?.Str("id") is { Length: > 0 } newId)
                    await client.GetAsync("Sources/SourceEnable", ("id", newId));
                return 0;
            }
            case "install-official" or "official-install":
            {
                // Upstream's InstallOfficialPlugins reads a cache that only OfficialPlugins()
                // fills, so it installs nothing unless that call happens first in the same
                // process. We always do both here.
                var ids = rest.Skip(1).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                if (opt.Value("id") is { Length: > 0 } single)
                    ids.Add(single);

                if (ids.Count == 0)
                {
                    stderr.WriteLine("usage: grayjay-cli plugins install-official <id> [<id> ...]   (see: plugins official)");
                    return 1;
                }

                await client.GetAsync("Sources/OfficialPlugins");
                var body = new JsonArray(ids.Select(id => (JsonNode)JsonValue.Create(id)).ToArray());
                var result = await client.PostAsync("Sources/InstallOfficialPlugins", body.ToJsonString());
                Emit(stdout, result, opt);

                if (!opt.Bool("no-enable"))
                {
                    foreach (var pluginId in ids)
                    {
                        try
                        {
                            await client.GetAsync("Sources/SourceEnable", ("id", pluginId));
                        }
                        catch (GrayjayApiException ex)
                        {
                            stderr.WriteLine($"warning: could not enable {pluginId}: {ex.Message.Split((char)10)[0]}");
                        }
                    }
                }

                return 0;
            }
            case "official":
            {
                var result = await client.GetAsync("Sources/OfficialPlugins");
                if (json) Emit(stdout, result, opt);
                else PrintPluginList(stdout, result);
                return 0;
            }
            default:
                stderr.WriteLine($"unknown plugins subcommand: {sub}");
                return 1;
        }
    }

    private static async Task<int> SettingsAsync(GrayjayApiClient client, string sub, List<string> rest, ParsedOptions opt, TextWriter stdout, TextWriter stderr)
    {
        switch (sub)
        {
            case "" or "get":
                Emit(stdout, await client.GetAsync("Settings/Settings"), opt);
                return 0;

            case "set":
            {
                var key = rest.Count > 1 ? rest[1] : null;
                var value = rest.Count > 2 ? rest[2] : null;
                if (key is null || value is null)
                {
                    stderr.WriteLine("usage: grayjay-cli settings set <key> <value>");
                    return 1;
                }

                Emit(stdout, await client.PostAsync("Settings/PersistSet", ToJsonLiteral(value), ("key", key)), opt);
                return 0;
            }

            case "source-get":
                Emit(stdout, await client.GetAsync("Settings/SourceSettings", ("id", rest.Count > 1 ? rest[1] : "")), opt);
                return 0;

            case "source-set":
            {
                var id = rest.Count > 1 ? rest[1] : null;
                var key = rest.Count > 2 ? rest[2] : null;
                var value = rest.Count > 3 ? rest[3] : null;
                if (id is null || key is null || value is null)
                {
                    stderr.WriteLine("usage: grayjay-cli settings source-set <id> <key> <value>");
                    return 1;
                }

                var body = new JsonObject { [key] = JsonNode.Parse(ToJsonLiteral(value)) };
                Emit(stdout, await client.PostAsync("Settings/SourceSettingsSave", body.ToJsonString(), ("id", id)), opt);
                return 0;
            }

            default:
                stderr.WriteLine($"unknown settings subcommand: {sub}");
                return 1;
        }
    }

    private static async Task<int> SubscriptionsAsync(GrayjayApiClient client, string sub, List<string> rest, ParsedOptions opt, TextWriter stdout, TextWriter stderr)
    {
        switch (sub)
        {
            case "" or "list":
                Emit(stdout, await client.GetAsync("Subscriptions/Subscriptions"), opt);
                return 0;

            case "subscribe":
                if (rest.Count < 2) { stderr.WriteLine("usage: grayjay-cli subscriptions subscribe <channel-url>"); return 1; }
                Emit(stdout, await client.GetAsync("Subscriptions/Subscribe", ("url", rest[1])), opt);
                return 0;

            case "unsubscribe":
                if (rest.Count < 2) { stderr.WriteLine("usage: grayjay-cli subscriptions unsubscribe <channel-url>"); return 1; }
                Emit(stdout, await client.GetAsync("Subscriptions/Unsubscribe", ("url", rest[1])), opt);
                return 0;

            case "latest":
            {
                var first = await client.GetAsync("Subscriptions/SubscriptionsLoad", ("updated", "false"));
                if (opt.Bool("all"))
                    Emit(stdout, await CollectAllAsync(client, first, "Subscriptions/SubscriptionsNextPage"), opt);
                else if (opt.Bool("json"))
                    Emit(stdout, first, opt);
                else
                    PrintContentList(stdout, "subscriptions feed", first);
                return 0;
            }

            default:
                stderr.WriteLine($"unknown subscriptions subcommand: {sub}");
                return 1;
        }
    }

    // ---------------------------------------------------------------- login

    /// <summary>
    /// How long the login command waits for the flow to finish by default: enough for a human
    /// to sign in and solve a captcha. <c>--wait</c> overrides it.
    /// </summary>
    private const int DefaultLoginWaitMs = 300000;

    private const int LoginPollMs = 200;

    /// <summary>How long the encrypted auth store is given after the login window closes.</summary>
    private const int LoginSettleMs = 5000;

    /// <summary>
    /// Waits for the login to land, and reports whether it did.
    ///
    /// Upstream's <c>Sources/SourceLogin</c> returns as soon as the browser window is open: its
    /// request interceptor closes that window once the plugin's login conditions are met, and
    /// the encrypted auth is written from the window's close handler. Nothing else signals
    /// completion, so the CLI waits for the state that produces instead of trusting the
    /// response - it watches the window (to know when the flow is over) and the plugin's own
    /// <c>hasLoggedIn</c> flag (to know the auth was stored).
    /// </summary>
    private static async Task<bool> ConfirmLoginAsync(
        Grayjay.ClientServer.IWindowProvider provider,
        GrayjayApiClient client,
        string pluginId,
        int budgetMs)
    {
        var login = provider as Grayjay.Cli.Login.PlaywrightWindowProvider;
        var windowClosed = login?.WaitForLoginWindowAsync();
        var deadline = DateTime.UtcNow.AddMilliseconds(budgetMs);

        var loggedIn = await HasAuthAsync(client, pluginId);
        while (!loggedIn)
        {
            if (windowClosed is { IsCompleted: true } || DateTime.UtcNow >= deadline)
                break;

            await Task.Delay(LoginPollMs);
            loggedIn = await HasAuthAsync(client, pluginId);
        }

        if (!loggedIn && windowClosed is { IsCompleted: false })
        {
            // The flow finished without anything closing the window (upstream only closes it
            // from an intercepted request, and the last one may already have been seen), so
            // close it the way it expects: that is what stores the captured auth.
            await login!.CloseLoginWindowAsync();
        }

        var settleEnd = DateTime.UtcNow.AddMilliseconds(Math.Min(LoginSettleMs, budgetMs));
        while (!loggedIn && DateTime.UtcNow < settleEnd)
        {
            await Task.Delay(LoginPollMs);
            loggedIn = await HasAuthAsync(client, pluginId);
        }

        if (loggedIn)
        {
            // hasLoggedIn flips in memory a moment before the encrypted store write finishes;
            // give that write the time a separate process needs it to have had.
            await Task.Delay(LoginPollMs);
        }

        return loggedIn;
    }

    /// <summary>
    /// Upstream's own answer to "is this plugin logged in": <c>PluginDescriptor.HasLoggedIn</c>
    /// is derived from the encrypted auth it stored, so this verifies the outcome of the flow
    /// rather than assuming it worked.
    /// </summary>
    private static async Task<bool> HasAuthAsync(GrayjayApiClient client, string pluginId)
    {
        var states = await client.GetAsync("Sources/SourceStates");
        foreach (var entry in states.Items())
        {
            if (entry?.Prop("config")?.Str("id") != pluginId)
                continue;

            return entry.Bool("hasLoggedIn") ?? false;
        }

        return false;
    }

    // ---------------------------------------------------------------- lazy pagers

    private static int WaitMs(ParsedOptions opt)
        => int.TryParse(opt.Value("wait"), out var ms) ? Math.Max(0, ms) : 20000;

    private static async Task<GrayjayEventStream?> ConnectEventsAsync(GrayjayApiClient client)
    {
        try
        {
            return await GrayjayEventStream.ConnectAsync(client.BaseUrl, client.Token);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("warning: could not open the event channel (" + ex.Message + "); lazy rows may stay unresolved");
            return null;
        }
    }

    private static bool HasUnresolvedPlaceholders(JsonNode? node)
    {
        foreach (var item in node.Items())
        {
            if (item is null)
                continue;

            var id = item.Prop("id");
            if (id is not null && id.Str("value") is null)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Multi-plugin pagers answer lazily: the HTTP call returns placeholder rows while the
    /// plugins are still working, and the resolved rows are pushed over <c>/ws</c> as
    /// <c>PagerUpdated</c> packets carrying the whole merged result set for that pager id.
    /// Each update therefore replaces our copy, until nothing is pending or we time out.
    /// </summary>
    private static async Task<JsonNode?> ResolveLazyAsync(GrayjayEventStream? events, JsonNode? first, int waitMs)
    {
        if (events is null || first is null || !HasUnresolvedPlaceholders(first))
            return first;

        var pagerId = first.Str("pagerID");
        if (pagerId is null)
            return first;

        var latest = first;
        using var timeout = new CancellationTokenSource(waitMs);

        try
        {
            await foreach (var ev in events.ReadAllAsync(timeout.Token))
            {
                if (!string.Equals(ev.Type, "PagerUpdated", StringComparison.Ordinal))
                    continue;
                if (!string.Equals(ev.Id, pagerId, StringComparison.Ordinal))
                    continue;
                if (ev.Payload is null)
                    continue;

                latest = ev.Payload;
                if (!HasUnresolvedPlaceholders(latest))
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Not every plugin answered in time; return what resolved.
        }

        return latest;
    }

    // ---------------------------------------------------------------- text rendering

    private static string ToJsonLiteral(string value)
        => value is "true" or "false" or "null" || long.TryParse(value, out _) || double.TryParse(value, out _)
            ? value
            : JsonSerializer.Serialize(value);

    private static void PrintPluginList(TextWriter writer, JsonNode? node)
    {
        var items = node.Items();
        if (items.Count == 0)
        {
            writer.WriteLine("(no plugins)");
            return;
        }

        foreach (var item in items)
        {
            // Sources/SourceStates -> { config, capabilities*, hasLoggedIn, hasCaptcha, hasUpdate }
            // Sources/OfficialPlugins -> bare PluginConfig objects.
            var config = item.Prop("config") ?? item;
            var id = config.Str("id") ?? "?";
            var name = config.Str("name") ?? "";
            var version = config.Str("version") ?? "";

            var flags = new List<string>();
            if (item.Bool("hasUpdate") == true) flags.Add("update");
            if (item.Bool("hasLoggedIn") == true) flags.Add("logged-in");
            if (item.Bool("hasCaptcha") == true) flags.Add("captcha");

            writer.WriteLine($"{id,-38} {name,-24} v{version,-6} {string.Join(", ", flags)}");
        }
    }

    private static void PrintContentList(TextWriter writer, string label, JsonNode? node)
    {
        var items = node.Items();
        writer.WriteLine($"{label}: {items.Count} item(s)");

        if (node.Str("exception") is { Length: > 0 } pagerError)
            writer.WriteLine($"  exception: {pagerError}");

        foreach (var item in items)
        {
            if (item is null)
                continue;

            var name = item.Str("name");
            var url = item.Str("url");

            if (name is null)
            {
                // Lazy row that never resolved (plugin still working, or it errored).
                var plugin = item.Prop("id")?.Str("pluginID") ?? "?";
                var error = item.Str("error");
                writer.WriteLine(error is { Length: > 0 } ? $"- (unresolved - {plugin}: {error})" : $"- (unresolved - {plugin})");
                continue;
            }

            var author = item.Prop("author")?.Str("name") ?? "";
            writer.WriteLine(string.IsNullOrEmpty(author) ? $"- {name}" : $"- {name}  [{author}]");
            if (!string.IsNullOrEmpty(url))
                writer.WriteLine($"    {url}");
        }
    }

    private static void PrintChannel(TextWriter writer, JsonNode? node)
    {
        var name = node.Str("name") ?? node.Str("Name") ?? "(unnamed channel)";
        var url = node.Str("url") ?? node.Str("Url") ?? "";
        writer.WriteLine($"{name}");
        if (!string.IsNullOrEmpty(url)) writer.WriteLine($"  {url}");
        if (node.Str("description") is { Length: > 0 } d) writer.WriteLine($"  {d}");
        writer.WriteLine($"  subscribers: {node.Str("subscribers") ?? node.Str("subscriberCount") ?? "?"}  videos: {node.Str("videoCount") ?? "?"}");
    }

    private static void PrintChannelContent(TextWriter writer, JsonNode? node)
    {
        var items = node.Items();
        writer.WriteLine($"channel content: {items.Count} item(s) (has more: {node.HasMore()})");

        if (node.Str("exception") is { Length: > 0 } pagerError)
            writer.WriteLine($"  exception: {pagerError}");

        foreach (var item in items)
        {
            if (item is null)
                continue;

            var name = item.Str("name");
            if (name is null)
            {
                // Lazy row that never resolved (plugin still working, or it errored).
                var plugin = item.Prop("id")?.Str("pluginID") ?? "?";
                var error = item.Str("error");
                writer.WriteLine(error is { Length: > 0 } ? $"- (unresolved - {plugin}: {error})" : $"- (unresolved - {plugin})");
                continue;
            }

            // A channel feed mixes videos and posts, so a row says which it is.
            writer.WriteLine($"- [{ContentKind(item)}] {name}");
            if (item.Str("url") is { Length: > 0 } url)
                writer.WriteLine($"    {url}");
        }
    }

    /// <summary>
    /// What kind of row a channel-content entry is. Plugins report it as <c>contentType</c>
    /// (1 = video, 2 = post); when a plugin leaves that out, the post-only body fields and the
    /// video-only ones decide instead.
    /// </summary>
    private static string ContentKind(JsonNode? item)
    {
        if (item is null)
            return "item";

        if (item.Bool("isLive") == true)
            return "live";

        switch (item.Num("contentType") ?? item.Num("ContentType"))
        {
            case 2: return "post";
            case 1: return "video";
        }

        if (item.Prop("textType") is not null || item.Prop("content") is not null)
            return "post";
        if (item.Prop("duration") is not null)
            return "video";

        return "item";
    }

    /// <summary>
    /// A post in text mode: metadata, then the body as text. Post bodies are html and a terminal
    /// is not a browser, so the tags come off; <c>--json</c> still carries the exact payload.
    /// </summary>
    private static void PrintPost(TextWriter writer, JsonNode? node)
    {
        var post = node.Prop("post") ?? node.Prop("Post") ?? node;
        var name = post.Str("name") ?? post.Str("Name") ?? "(untitled post)";
        var author = post.Prop("author")?.Str("name") ?? "";
        writer.WriteLine(name);
        if (!string.IsNullOrEmpty(author)) writer.WriteLine($"  by {author}");
        if (PostDate(post) is { Length: > 0 } date) writer.WriteLine($"  {date}");

        if (post.Str("content") is { Length: > 0 } body)
        {
            var text = HtmlToText(body);
            if (text.Length > 0)
                writer.WriteLine($"  {text[..Math.Min(text.Length, 2000)]}");
        }

        if ((post.Prop("images") ?? post.Prop("Images")) is JsonArray images && images.Count > 0)
            writer.WriteLine($"  images: {images.Count}");
    }

    /// <summary>Plugins report a post's date as a unix timestamp or as text; print either.</summary>
    private static string? PostDate(JsonNode? post)
        => post.Num("dateTime") is { } seconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : post.Str("dateTime");

    private static string HtmlToText(string html)
    {
        var text = Regex.Replace(html, @"<br\s*/?>|</p>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", string.Empty);
        text = System.Net.WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    /// <summary>
    /// Starts a video download through upstream's download controller. The transfer runs inside the
    /// host process, so the default is to stay alive until it finishes; <c>--detach</c> (or
    /// <c>--wait 0</c>) returns as soon as the download is queued, which is what a running
    /// <c>serve</c> daemon needs.
    /// </summary>
    private static async Task<int> DownloadAsync(GrayjayApiClient client, List<string> rest, ParsedOptions opt, bool json, TextWriter stdout, TextWriter stderr)
    {
        if (rest.Count == 0)
        {
            WriteDownloadUsage(stderr);
            return 1;
        }

        var valid = TryIndex(opt, "video", out var videoOpt);
        valid &= TryIndex(opt, "audio", out var audioOpt);
        valid &= TryIndex(opt, "subtitle", out var subtitleOpt);
        valid &= TryIndex(opt, "manifest", out var manifestOpt);
        if (!valid)
        {
            WriteDownloadUsage(stderr);
            return 1;
        }

        // LoadDownloadSources fills the controller's single loaded-sources slot and returns the id
        // that Download then requires; the two calls have to share one host process.
        var sources = await client.GetAsync("Download/LoadDownloadSources", ("url", rest[0]));
        var id = sources.Str("ID");
        if (string.IsNullOrEmpty(id))
        {
            stderr.WriteLine("upstream returned no download id for " + rest[0]);
            return 3;
        }

        var videoIndex = videoOpt ?? 0;
        var audioIndex = audioOpt ?? (sources.Items("AudioSources").Count > 0 ? 0 : -1);
        var subtitleIndex = subtitleOpt ?? -1;

        // A manifest source is downloaded by variant, and upstream rejects a negative index when
        // the chosen source is one.
        var manifestIndex = -1;
        if (sources.Prop("ManifestSources") is JsonObject manifests
            && manifests.TryGetPropertyValue(videoIndex.ToString(), out var variants)
            && variants is JsonArray { Count: > 0 })
        {
            manifestIndex = manifestOpt ?? 0;
        }

        JsonNode? started;
        try
        {
            started = await client.GetAsync("Download/Download",
                ("id", id),
                ("videoIndex", videoIndex.ToString()),
                ("audioIndex", audioIndex.ToString()),
                ("subtitleIndex", subtitleIndex.ToString()),
                ("manifestIndex", manifestIndex.ToString()));
        }
        catch (GrayjayApiException ex) when (ex.StatusCode == 400
            && ex.ResponseBody.Contains("Already downloaded", StringComparison.OrdinalIgnoreCase))
        {
            // Upstream refuses a second start while the same video is already in the in-progress
            // list, which is the state the caller was asking for, so report it instead of failing.
            if (json)
                Emit(stdout, await client.GetAsync("Download/GetDownloading"), opt);
            else
                stdout.WriteLine(rest[0] + ": already downloading");
            return 0;
        }

        var startedVideo = started.Prop("Video");
        var name = startedVideo?.Str("Name") ?? started.Str("Name") ?? rest[0];
        // Identity is the plugin id plus the value: a download for the same value under another
        // plugin is a different video, and a stale entry from one must not be read as this one.
        var pluginId = startedVideo?.Prop("ID")?.Str("PluginID");
        var videoKey = startedVideo?.Prop("ID")?.Str("Value");

        var waitMs = int.TryParse(opt.Value("wait"), out var requestedWait) ? Math.Max(0, requestedWait) : 600_000;
        if (opt.Bool("detach") || waitMs == 0)
        {
            if (json)
            {
                Emit(stdout, started, opt);
                return 0;
            }

            stdout.WriteLine(name + ": queued");
            stdout.WriteLine($"  video index {videoIndex}, audio index {audioIndex}, subtitle index {subtitleIndex}");
            stdout.WriteLine("  the transfer runs in the host process, so keep a `serve` daemon running");
            return 0;
        }

        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(waitMs);
        var lastLine = string.Empty;
        string? lastError = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            var active = FindDownload(await client.GetAsync("Download/GetDownloading"), pluginId, videoKey, name);
            if (active is null)
                break;

            lastError = active.Str("Error") ?? lastError;
            var ratio = Ratio(active, "Progress");
            var percent = ratio is null ? null : (double?)Math.Round(ratio.Value <= 1.0 ? ratio.Value * 100 : ratio.Value);
            var line = $"{name}: {(percent is null ? string.Empty : percent.Value.ToString("0") + "%, ")}{DownloadStateName(active)}";
            if (line != lastLine)
            {
                // --json promises machine-readable stdout, so progress only goes out in text mode.
                if (!json)
                    stdout.WriteLine(line);
                lastLine = line;
            }

            await Task.Delay(500);
        }

        // Upstream moves the entry through VALIDATING and FINALIZING after it leaves the in-progress
        // list, so the finished entry can appear a moment later. Once upstream has reported an error
        // there is nothing left to wait for, so the grace period shrinks to a check.
        var grace = lastError is null ? 20 : 2;
        JsonNode? finished = null;
        for (var attempt = 0; attempt < grace && finished is null; attempt++)
        {
            finished = FindDownload(await client.GetAsync("Download/GetDownloaded"), pluginId, videoKey, name);
            if (finished is null)
                await Task.Delay(500);
        }

        if (finished is not null)
        {
            if (json)
            {
                Emit(stdout, finished, opt);
                return 0;
            }

            stdout.WriteLine(name + ": downloaded");
            // Adaptive sources arrive as separate tracks, so report every file that landed rather
            // than only the video and leave the audio unmentioned.
            foreach (var key in new[] { "VideoSources", "AudioSources", "SubtitleSources" })
            {
                foreach (var source in finished.Items(key))
                {
                    var path = source.Str("FilePath");
                    if (!string.IsNullOrEmpty(path))
                        stdout.WriteLine("  " + path);
                }
            }
            return 0;
        }

        if (!string.IsNullOrEmpty(lastError))
            stderr.WriteLine(lastError);
        stderr.WriteLine(name + ": download did not complete");
        return 3;
    }

    private static void WriteDownloadUsage(TextWriter stderr)
        => stderr.WriteLine("usage: grayjay-cli download <url> [--video N] [--audio N] [--subtitle N] [--manifest N] [--detach] [--wait <ms>]");

    /// <summary>Reads an optional numeric option; false means it was present but not a number.</summary>
    private static bool TryIndex(ParsedOptions opt, string name, out int? value)
    {
        value = null;
        var raw = opt.Value(name);
        if (raw is null)
            return true;
        if (!int.TryParse(raw, out var parsed))
            return false;
        value = parsed;
        return true;
    }

    /// <summary>
    /// Finds a download by the video's platform id, or by name when that is all the entry carries.
    /// The plugin id is part of the identity: two plugins can report the same value for different
    /// videos, and upstream compares the whole platform id itself.
    /// </summary>
    private static JsonNode? FindDownload(JsonNode? list, string? pluginId, string? videoKey, string? name)
    {
        if (list is not JsonArray array)
            return null;

        if (!string.IsNullOrEmpty(videoKey))
        {
            foreach (var entry in array)
            {
                var id = Identity(entry).Prop("ID");
                if (id?.Str("Value") != videoKey)
                    continue;
                if (!string.IsNullOrEmpty(pluginId) && id.Str("PluginID") is { Length: > 0 } entryPlugin && entryPlugin != pluginId)
                    continue;
                return entry;
            }
        }

        if (!string.IsNullOrEmpty(name))
        {
            foreach (var entry in array)
            {
                if (Identity(entry).Str("Name") == name)
                    return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// The part of an entry that carries the video's identity. GetDownloading nests it under
    /// <c>Video</c>, while GetDownloaded puts the same fields at the top level and gives the entry
    /// its own <c>Video</c> that only holds sources and has no id at all.
    /// </summary>
    private static JsonNode? Identity(JsonNode? entry)
        => entry?.Prop("Video")?.Prop("ID") is not null ? entry.Prop("Video") : entry;

    /// <summary>
    /// Upstream serializes <c>DownloadState</c> as a number over HTTP (QUEUE is 1 through ERROR is
    /// 7), which is not readable on its own; a string state is passed through unchanged.
    /// </summary>
    private static string DownloadStateName(JsonNode? entry)
    {
        var raw = entry.Str("State");
        return raw switch
        {
            "1" => "QUEUED",
            "2" => "PREPARING",
            "3" => "DOWNLOADING",
            "4" => "VALIDATING",
            "5" => "FINALIZING",
            "6" => "COMPLETED",
            "7" => "ERROR",
            null or "" => "?",
            _ => raw
        };
    }

    /// <summary>Progress arrives as 0..1, but tolerate a percentage.</summary>
    private static double? Ratio(JsonNode? node, string name)
    {
        if (node.Prop(name) is not JsonValue value)
            return null;
        if (value.TryGetValue<double>(out var ratio))
            return ratio;
        if (value.TryGetValue<long>(out var whole))
            return whole;
        return null;
    }

    private static void PrintVideo(TextWriter writer, JsonNode? node)
    {
        var video = node.Prop("video") ?? node.Prop("Video") ?? node;
        var name = video.Str("name") ?? video.Str("Name") ?? "(unnamed video)";
        var author = video.Prop("author")?.Str("name") ?? "";
        writer.WriteLine(name);
        if (!string.IsNullOrEmpty(author)) writer.WriteLine($"  by {author}");
        if (video.Str("description") is { Length: > 0 } desc)
            writer.WriteLine($"  {desc[..Math.Min(desc.Length, 500)]}");

        var sources = video.Prop("videoSources") ?? video.Prop("VideoSources");
        if (sources is JsonArray arr)
        {
            writer.WriteLine($"  video sources: {arr.Count}");
            foreach (var s in arr)
            {
                if (s is null) continue;
                var format = s.Str("format") ?? s.Str("Format") ?? "?";
                var quality = s.Str("quality") ?? s.Str("Quality") ?? "";
                writer.WriteLine($"    - {format} {quality}");
            }
        }
    }

    private static void PrintComments(TextWriter writer, JsonNode? node)
    {
        var items = node.Items();
        writer.WriteLine($"comments: {items.Count} item(s) (has more: {node.HasMore()})");

        if (node.Str("exception") is { Length: > 0 } pagerError)
            writer.WriteLine($"  exception: {pagerError}");

        foreach (var item in items)
        {
            var comment = item.Prop("object") ?? item.Prop("Object") ?? item;
            var message = comment.Str("message") ?? comment.Str("Message") ?? "";
            var author = comment.Prop("author")?.Str("name") ?? "";
            writer.WriteLine($"- {author}: {message.Replace('\n', ' ')}");
        }
    }

    // ---------------------------------------------------------------- usage

    /// <summary>One command as it appears in the list: the name to look it up by, the form, and what it does.</summary>
    private sealed record UsageCommand(string Name, string Form, string? Description);

    /// <summary>A run of related commands, with any notes that belong to all of them.</summary>
    private sealed record UsageGroup(UsageCommand[] Commands, string[] Notes);

    /// <summary>
    /// The one place commands and their parameters are written down. Both the full list and
    /// <c>help &lt;command&gt;</c> render from this, so the two cannot drift apart.
    /// </summary>
    private static readonly UsageGroup[] UsageGroups =
    [
        new UsageGroup(
            [
                new UsageCommand("help", "help [command]", "Show this list, or one command's parameters"),
                new UsageCommand("version", "version", "Show CLI and upstream version, data directory"),
                new UsageCommand("doctor", "doctor", "Check environment and boot the headless engine once"),
                new UsageCommand("serve", "serve", "Keep a headless server running and print its url/token"),
                new UsageCommand("api", "api [METHOD] <path> [--body]", "Call any Grayjay REST endpoint directly"),
            ],
            []),
        new UsageGroup(
            [
                new UsageCommand("plugins", "plugins [list]", "List installed plugins"),
                new UsageCommand("plugins", "plugins details|enable|disable|delete <id>", null),
                new UsageCommand("plugins", "plugins install <url>", "Install a plugin from a plugin-config url"),
                new UsageCommand("plugins", "plugins official", "List official plugins"),
                new UsageCommand("plugins", "plugins install-official <id>", "Install + enable official plugin(s) by id"),
            ],
            []),
        new UsageGroup(
            [
                new UsageCommand("login", "login <id>", "Sign in to a plugin (opens a browser; see below)"),
                new UsageCommand("logout", "logout <id>", "Forget a plugin's stored auth"),
            ],
            [
                "  Login opens a real browser window (Playwright/Chromium) so you can sign in by hand,",
                "  including captchas. It waits until the plugin reports a stored login (default: 5 min,",
                "  bounded by --wait), so a script never exits before the auth is persisted. Environment:",
                "    GRAYJAY_CLI_BROWSER_HEADLESS=1   run the browser without a display",
                "    GRAYJAY_CLI_BROWSER=<path>       use a specific Chromium/Chrome binary",
                "    GRAYJAY_CLI_NO_WINDOWS=1         disable the provider (login/captcha then fail)",
            ]),
        new UsageGroup(
            [
                new UsageCommand("settings", "settings get | set <key> <value>", null),
                new UsageCommand("settings", "settings source-get <id> | source-set <id> <key> <value>", null),
            ],
            []),
        new UsageGroup(
            [
                new UsageCommand("search", "search <query> [--type video|channel|playlist] [--all]", null),
                new UsageCommand("home", "home [--page-size N] [--all]", null),
                new UsageCommand("channel", "channel <url> [--content]", "Channel metadata, or its videos and posts with --content"),
                new UsageCommand("video", "video <url>", "Load video details"),
                new UsageCommand("post", "post <url>", "Load post details"),
                new UsageCommand("play", "play <url>", "Resolve a playable source (SourceAuto)"),
                new UsageCommand("comments", "comments <url> [--all]", null),
                new UsageCommand("subscriptions", "subscriptions [list] | subscribe <url> | unsubscribe <url> | latest [--all]", null),
                new UsageCommand("history", "history [--all]", null),
                new UsageCommand("playlists", "playlists [list] | get <id>", null),
                new UsageCommand("download", "download <url> [--video N] [--audio N] [--subtitle N] [--manifest N] [--detach] [--wait <ms>]", null),
                new UsageCommand("downloads", "downloads sources <url> | downloads list | downloads active", null),
            ],
            []),
    ];

    private const string GlobalOptionsBlock = """
        Global options
          --json                         Emit raw JSON (default for most commands is JSON)
          --compact                      Single-line JSON
          --attach                       Reuse a running `serve` daemon
          --base-url <url> --token <t>   Target an existing server instead of booting one
          --server                       Bind all interfaces (port 11338) instead of loopback
          --no-token                     Drop the _token requirement. For clients that cannot send
                                         headers, such as an external player opening a playback url.
                                         Loopback only - it makes the whole API anyone-callable
          --window-id <id>               Window state id (default: cli)
          --wait <ms>                    How long to wait for lazy search/home rows (default: 20000),
                                         for a login to complete (default: 300000), and for a download
                                         to finish (default: 600000)
          --no-enable                    With plugins install/install-official: install without enabling
          --verbose                      Show everything the engine logs, not only its warnings and
                                         errors (off by default)
        """;

    /// <summary>A command line as it appears in the list, with the description in its column.</summary>
    private static string RenderCommand(UsageCommand command)
        => command.Description is null
            ? "  " + command.Form
            : "  " + command.Form.PadRight(31) + command.Description;

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine($"grayjay-cli {CliVersion} - headless Grayjay client (plugins, login, search, video, posts, comments, downloads)");
        writer.WriteLine();
        writer.WriteLine("Usage: grayjay-cli <command> [options]");
        writer.WriteLine();
        writer.WriteLine("Commands");

        for (var i = 0; i < UsageGroups.Length; i++)
        {
            if (i > 0)
                writer.WriteLine();

            foreach (var command in UsageGroups[i].Commands)
                writer.WriteLine(RenderCommand(command));

            if (UsageGroups[i].Notes.Length > 0)
            {
                writer.WriteLine();
                foreach (var note in UsageGroups[i].Notes)
                    writer.WriteLine(note);
            }
        }

        writer.WriteLine();
        writer.WriteLine(GlobalOptionsBlock);
        writer.WriteLine();
        writer.WriteLine("Paths and data live in the shared Grayjay profile (see `version`).");
    }

    /// <summary>
    /// Prints one command's parameters, and its notes when it has any. Returns false when the
    /// name is not a command, so the caller can report the typo rather than print something
    /// unrelated.
    /// </summary>
    private static bool PrintCommandUsage(TextWriter writer, string command)
    {
        var matches = UsageGroups
            .SelectMany(group => group.Commands.Select(entry => (Group: group, Command: entry)))
            .Where(match => match.Command.Name.Equals(command, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
            return false;

        foreach (var match in matches)
        {
            writer.WriteLine($"grayjay-cli {match.Command.Form}");
            if (match.Command.Description is not null)
                writer.WriteLine("  " + match.Command.Description);
        }

        if (matches[0].Group.Notes.Length > 0)
        {
            writer.WriteLine();
            foreach (var note in matches[0].Group.Notes)
                writer.WriteLine(note);
        }

        writer.WriteLine();
        writer.WriteLine("Global options apply here too; `grayjay-cli help` lists them.");
        return true;
    }
}

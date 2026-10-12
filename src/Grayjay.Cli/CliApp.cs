using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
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
                PrintUsage(stdout);
                return 0;
            case "version":
                return Version(stdout);
            case "doctor":
                return await DoctorAsync(opt, stdout);
            case "serve":
                return await ServeAsync(opt, stdout);
            case "api":
                return await ApiAsync(opt, rest, stdout);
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
            TokenSecurity = true,
            WindowProvider = WindowProviderFactory.TryCreate(),
            Token = opt.Value("token")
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

    private static async Task<int> ServeAsync(ParsedOptions opt, TextWriter stdout)
    {
        await using var host = await GrayjayHost.StartAsync(new GrayjayHostOptions
        {
            ServerMode = opt.Bool("server"),
            TokenSecurity = true,
            WindowProvider = WindowProviderFactory.TryCreate(),
            Token = opt.Value("token")
        });

        DaemonRegistry.Save(host);

        EmitObject(stdout, new
        {
            url = host.BaseUrl,
            token = host.Token,
            pid = Environment.ProcessId,
            registry = DaemonRegistry.FilePath,
            note = "one-shot commands can use --attach; other clients must send the _token header"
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

    private static async Task<int> ApiAsync(ParsedOptions opt, List<string> rest, TextWriter stdout)
    {
        if (rest.Count == 0)
        {
            Console.Error.WriteLine("usage: grayjay-cli api [METHOD] <path> [--body <json>]");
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
                    return await SettingsAsync(client, sub, rest, opt, stdout);

                case "search":
                {
                    var query = string.Join(' ', rest);
                    if (string.IsNullOrWhiteSpace(query))
                    {
                        stderr.WriteLine("usage: grayjay-cli search <query> [--type video|channel|playlist|post] [--all]");
                        return 1;
                    }

                    var type = opt.Value("type")?.ToLowerInvariant() switch
                    {
                        "channel" => 60,
                        "playlist" => 4,
                        "post" => 2,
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

                    if (json)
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

                    if (json)
                        Emit(stdout, result, opt);
                    else
                        PrintContentList(stdout, "home", result);
                    return 0;
                }

                case "channel":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli channel <url>");
                        return 1;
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

                case "play":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli play <url>");
                        return 1;
                    }

                    // SourceAuto resolves sources for the video currently loaded in this
                    // window state, so the video has to be loaded first.
                    var requestId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    await client.GetAsync("Details/VideoLoad", ("url", rest[0]), ("requestId", requestId.ToString()));
                    var result = await client.GetAsync("Details/SourceAuto", ("url", rest[0]));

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

                    stderr.WriteLine("usage: grayjay-cli downloads sources <url> | downloads list");
                    return 1;
                }

                case "login":
                {
                    if (rest.Count == 0)
                    {
                        stderr.WriteLine("usage: grayjay-cli login <plugin-id>");
                        return 1;
                    }

                    if (WindowProviderFactory.TryCreate() is null)
                    {
                        stderr.WriteLine("Plugin login needs the Grayjay.Cli.Login module (Playwright-backed window provider), which is not present in this build.");
                        stderr.WriteLine("Install it (dotnet build src/Grayjay.Cli.Login) and re-run. See docs/ARCHITECTURE.md.");
                        return 2;
                    }

                    var result = await client.GetAsync("Sources/SourceLogin", ("id", rest[0]));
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

    private static async Task<int> SettingsAsync(GrayjayApiClient client, string sub, List<string> rest, ParsedOptions opt, TextWriter stdout)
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
                    Console.Error.WriteLine("usage: grayjay-cli settings set <key> <value>");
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
                    Console.Error.WriteLine("usage: grayjay-cli settings source-set <id> <key> <value>");
                    return 1;
                }

                var body = new JsonObject { [key] = JsonNode.Parse(ToJsonLiteral(value)) };
                Emit(stdout, await client.PostAsync("Settings/SourceSettingsSave", body.ToJsonString(), ("id", id)), opt);
                return 0;
            }

            default:
                Console.Error.WriteLine($"unknown settings subcommand: {sub}");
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

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine($"""
grayjay-cli {CliVersion} - headless Grayjay client (plugins, login, search, video, comments, downloads)

Usage: grayjay-cli <command> [options]

Commands
  version                        Show CLI and upstream version, data directory
  doctor                         Check environment and boot the headless engine once
  serve                          Keep a headless server running and print its url/token
  api [METHOD] <path> [--body]   Call any Grayjay REST endpoint directly

  plugins [list]                 List installed plugins
  plugins details|enable|disable|delete <id>
  plugins install <url>          Install a plugin from a plugin-config url
  plugins official               List official plugins
  plugins install-official <id>  Install + enable official plugin(s) by id

  login <id> / logout <id>       Plugin login/logout (opens a browser; see below)
  logout <id>                    Forget a plugin's stored auth

  Login opens a real browser window (Playwright/Chromium) so you can sign in by hand,
  including captchas. Environment:
    GRAYJAY_CLI_BROWSER_HEADLESS=1   run the browser without a display
    GRAYJAY_CLI_BROWSER=<path>       use a specific Chromium/Chrome binary
    GRAYJAY_CLI_NO_WINDOWS=1         disable the provider (login/captcha then fail)

  settings get | set <key> <value>
  settings source-get <id> | source-set <id> <key> <value>

  search <query> [--type video|channel|playlist|post] [--all]
  home [--page-size N] [--all]  channel <url>
  video <url>                    Load video details
  play <url>                     Resolve a playable source (SourceAuto)
  comments <url> [--all]
  subscriptions [list] | subscribe <url> | unsubscribe <url> | latest [--all]
  history [--all]
  playlists [list] | get <id>
  downloads sources <url> | downloads list

Global options
  --json                         Emit raw JSON (default for most commands is JSON)
  --compact                      Single-line JSON
  --attach                       Reuse a running `serve` daemon
  --base-url <url> --token <t>   Target an existing server instead of booting one
  --server                       Bind all interfaces (port 11338) instead of loopback
  --window-id <id>               Window state id (default: cli)
  --wait <ms>                    How long to wait for lazy search/home rows (default: 20000)

Paths and data live in the shared Grayjay profile (see `version`).
""");
    }
}

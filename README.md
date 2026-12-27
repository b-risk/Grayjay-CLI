> [!NOTE]
> This project was completely AI generated, I do not intend really on maintaining this unless there is demand, and therefore I do not recommend using the project. That being said, as far as I can tell it (mostly) works and is useful for debugging plugins without access to a phone. If FUTO would like me to remove this repo I will also comply, however it uses no Grayjay code at all.


# grayjay-cli

A headless CLI for [Grayjay](https://grayjay.app): load plugins, sign in to them, and drive
the full Grayjay feature set - search, home, channels, video details, playback sources,
comments, subscriptions, history, playlists, downloads - from a terminal or a script.

It is a **thin client, not a reimplementation**. Grayjay.Desktop is already a client/server
application; this repo boots its engine + REST server headless and drives the existing API.
No Grayjay source is copied into this repository - upstream is fetched pinned by
`scripts/bootstrap.sh` and referenced as a dependency.

## How it works

```
grayjay-cli <command>            (one-shot)   ─┐
grayjay-cli serve               (daemon)      ─┼─►  HTTP + /ws  ─►  Grayjay's own
grayjay-cli --attach <command>  (to daemon)   ─┘                   REST server + engine
                                                                   (unmodified upstream)
```

* `Grayjay.Cli.Client` - standalone typed HTTP/WebSocket client for the Grayjay API, with no
  dependency on Grayjay assemblies.
* `Grayjay.Cli.Host` - boots upstream `StateApp` + `GrayjayServer` headless (Kestrel on
  loopback) and starts the CEF browser process (`CefRuntime`) when the build ships it, so
  browser-backed plugins work without the desktop window.
* `Grayjay.Cli.Login` - a Playwright/Chromium-backed `IWindowProvider`, the one piece upstream
  is missing for headless use. It restores plugin login and captcha support by replaying the
  same request/cookie capture events the CEF window sends.
* `Grayjay.Cli` - argument parsing, commands, output.

Both modes run the same code path (HTTP against the local server), so every command - and
`grayjay-cli api`, which calls any endpoint directly - exercises the real upstream API rather
than a parallel implementation. Responses are passed through as JSON.

See `docs/ARCHITECTURE.md` for the longer version.

## Requirements

* .NET SDK 8.0 or 10.0 (the CLI targets `net8.0` and rolls forward, so either runtime works).
* `git` for the bootstrap step.
* Chromium for `login` (Playwright-managed; see [Login](#login)).
* Linux x64 is the tested platform. `scripts/native-deps.sh` supports `--rid linux-arm64` too.

## Quick start

```bash
git clone <this repo> grayjay-cli && cd grayjay-cli

# 1. Fetch the pinned upstream sources + native deps (see below for details)
scripts/bootstrap.sh

# 2. Build
dotnet build Grayjay.Cli.slnx

# 3. Use it
dotnet src/Grayjay.Cli/bin/Debug/net8.0/grayjay-cli.dll doctor
```

That build is the development one, and it logs the same as any other: the terminal carries
upstream's warnings and errors, and `--verbose` shows the rest. The
[standalone binary](#a-standalone-binary) is the one to hand to other people.

`bootstrap.sh` does three things: clones `Grayjay.Desktop` at a pinned commit into `grayjay/`
(git-ignored, never vendored), initialises its nested submodules, and materialises the
Git-LFS-tracked native binaries (`ffmpeg`, `libcurlshim.so`, `libcurl-impersonate.so`,
`libsteam_api.so`, `FUTO.Updater.Client`) via `scripts/native-deps.sh`. Without that last
step those files would remain 130-byte LFS pointers and media muxing or browser-impersonating
plugin HTTP would fail at runtime.

You do not need `git-lfs` installed. When it is missing, or when `~/.gitconfig` still points at
a `git-lfs` that is no longer there, the checkout leaves those pointer files in place and
`native-deps.sh` fetches the real bytes from the repository's LFS endpoint, checking each one
against its sha256.

The build itself downloads nothing by default: `Directory.Build.props` sets
`JustCefSkipRuntimeDownload=true`, so upstream's ~360 MB CEF browser is neither fetched nor
shipped. The host then logs that it has no browser, and only plugins that use the engine's
browser package (YouTube) refuse their browser-backed calls. Pass
`-p:JustCefSkipRuntimeDownload=false` for a build that ships the browser; the host starts it.
The flag governs both download and copy, so a later build without it removes `cef/` from the
output directory again. Rebuild with the flag before running a browser-backed command, or the
host will report that no browser runtime is present.

### A standalone binary

```bash
dotnet publish src/Grayjay.Cli/Grayjay.Cli.csproj -c Release -o publish \
  -p:JustCefSkipRuntimeDownload=false
# ~784 MB: the engine, its web UI, ffmpeg, and the ~360 MB browser it drives.
./publish/grayjay-cli <command>
```

Carry the browser flag. Without it the bundle is ~356 MB and has no `cef/`, so the host starts
without a browser and every plugin that uses the engine's browser package (YouTube) fails its
browser-backed calls. A binary you hand to someone else should have it.

Publish into a directory of its own rather than run out of `bin/`: only a publish carries the
engine's web UI (`wwwroot/`), which it refuses to start without. The build output in `bin/` picks
that folder up as a side effect of the build and is not the thing to copy to another machine.

## Commands

```
grayjay-cli <command> [options]

  version                        CLI + upstream version, data directory
  help [command]                 Show the command list, or one command's parameters
  doctor                         Check the environment, boot the engine once
  serve                          Run headless and print url/token (daemon)
  api [METHOD] <path> [--body]   Call any Grayjay REST endpoint directly

  plugins [list]                 List installed plugins
  plugins details|enable|disable|delete <id>
  plugins install <url>          Install from a plugin-config URL
  plugins official               List official plugins
  plugins install-official <id>  Install + enable official plugin(s) by id

  login <id> / logout <id>       Sign in to / forget auth for a plugin

  settings get | set <key> <value>
  settings source-get <id> | source-set <id> <key> <value>

  search <query> [--type video|channel|playlist] [--all]
  home [--page-size N] [--all]
  channel <url>
  video <url>                    Video details
  play <url>                     Resolve a playable source (SourceAuto)
  comments <url> [--all]
  subscriptions [list] | subscribe <url> | unsubscribe <url> | latest [--all]
  history [--all]
  playlists [list] | get <id>
  download <url> [--video N] [--audio N] [--subtitle N] [--manifest N] [--detach] [--wait <ms>]
  downloads sources <url> | downloads list | downloads active
```

### Global options

| Option | Meaning |
| --- | --- |
| `--json` / `--compact` | Raw JSON output; `--compact` for a single line |
| `--attach` | Reuse a running `serve` daemon instead of booting the engine |
| `--base-url <url> --token <t>` | Talk to any Grayjay server |
| `--server` | With `serve`: bind all interfaces on port 11338 instead of loopback |
| `--no-token` | Drop the `_token` requirement, for players that cannot send headers; see [Playing in another player](#playing-in-another-player) |
| `--window-id <id>` | Window/state identity (default `cli`) |
| `--wait <ms>` | How long to wait: lazy result rows (default 20000), a login (300000), a download (600000) |
| `--no-enable` | With `plugins install` / `install-official`: install without enabling |
| `--verbose` | Show everything the engine logs, not only its warnings and errors |

Options may appear before or after the subcommand (`--attach plugins list` and
`plugins list --attach` are equivalent). Boolean flags never consume the next argument.

Notes:

* `--all` flattens a lazy pager by following the matching `.../NextPage` endpoint
  (`Search/SearchNextPage`, `Home/HomeNextPage`, `Details/CommentsNextPage`, ...), bounded to 25 pages.
* `--page-size` is passed to `HomeLoadLazy` as `initialPageSize`; plugins treat it as a hint and
  may return more rows than requested.
* `play` returns upstream's source descriptor (`{url, type, videoIndex, ...}`). For HLS sources the
  `url` is server-relative (`/details/SourceHLS?...`), because the server itself streams the media;
  text mode prints it resolved against the server, and `--json` consumers resolve it the same way
  (prefix with `--base-url`).
* Results go to stdout and the engine's own log goes to stderr, so `grayjay-cli plugins > out.txt`
  is clean. How much of that log reaches the terminal is decided in one place: warnings and errors
  by default, everything under `--verbose`. Entries below the level are dropped before they are
  written, which also covers upstream's startup logger, the one that writes at Verbose while the
  settings are being read and reports its own cancellation as it is replaced. Grayjay's own setting
  still applies, but only downwards: set it to Error and the terminal carries errors alone.
* The browser process keeps its output to itself. Unless `--verbose` is set it goes to
  `browser-console.log` in the data directory (`grayjay-cli version` prints where that is), so GTK
  warnings and Chromium's startup chatter stay out of your terminal, and `--verbose` streams them
  instead.

### Examples

```bash
# Install and enable an official plugin, then search it
grayjay-cli plugins install-official youtube
grayjay-cli search "linux" --type video --wait 8000

# Details and a playable source for a video
grayjay-cli video "lbry://SomeVideo#abcdef"
grayjay-cli play  "lbry://SomeVideo#abcdef"

# Any endpoint the API exposes
grayjay-cli api GET  Sources/SourceStates
grayjay-cli api POST Search/SearchLoadLazy --body '{"type":1,"query":"linux"}'

# Change a plugin setting
grayjay-cli settings source-set <plugin-id> showShortsInHome True
```

### Downloads

`download <url>` loads the video's sources, starts the download, and stays alive until it
finishes, printing progress as the percentage or state changes. It then reports the finished
file:

```bash
grayjay-cli download https://www.youtube.com/watch?v=jNQXAC9IVRw
grayjay-cli downloads active          # what is in progress right now
grayjay-cli downloads list            # what has finished
```

It downloads the first video and audio source, which the source lists report best-first, and no
subtitle. To pick something else, look at the indexes first and pass them back:

```bash
grayjay-cli downloads sources https://www.youtube.com/watch?v=jNQXAC9IVRw   # indexes and variants
grayjay-cli download https://www.youtube.com/watch?v=jNQXAC9IVRw --video 1 --audio 0 --subtitle 0
grayjay-cli download https://example.com/stream --manifest 1                # HLS variant
```

The transfer runs inside the host process, so a command that returned early would stop it. That
is why the command waits by default, and why `--detach` (or `--wait 0`) is only useful against a
running daemon: it queues the download and returns, leaving `serve` or `--attach` to finish it.
The wait is bounded by `--wait <ms>`, 10 minutes by default; a download that does not finish
exits 3 rather than reporting success.

Files land in the `downloads` folder of the data directory that `grayjay-cli version` prints,
next to the plugin and database files. Adaptive sources are stored as separate tracks, so one
download can produce a video file and an audio file; the desktop app plays them as a pair, and an
external player needs them muxed first.

### Playing in another player

`play` resolves a source and prints the url a player should open. That url points back at the
server, which **streams the media itself** (it injects the headers and cookies a provider's CDN
expects), so two things have to hold for an external player to use it:

1. The serving host has to stay alive for the whole playback. A one-shot `play` boots a host,
   prints the url and exits, taking the server with it; run `serve` instead and resolve through
   it with `--attach`.
2. The player has to be able to fetch that url. It sits behind the `_token` header check, and
   some players cannot send headers at all - VLC, for one: it has `--http-referrer` and
   `--http-user-agent` but no option for an arbitrary header. `--no-token` on the daemon drops the
   requirement for exactly this case.

```bash
# terminal 1: a daemon with the token check off (loopback only)
grayjay-cli serve --no-token

# terminal 2: resolve through it and hand the url to the player
flatpak run org.videolan.VLC "$(grayjay-cli play --attach 'https://www.youtube.com/watch?v=jNQXAC9IVRw' | head -1)"
```

`--no-token` makes every endpoint callable by anything that can reach the port. That is an
acceptable, deliberate trade only because the default server is loopback-only; with `--server`
it would put the whole API on every interface, so `serve` warns when the two are combined. Leave
the token on if your player can send headers (mpv: `--http-header-fields="_token: <token>"`, taking
the token from `~/.local/share/Grayjay/cli-daemon.json`).

## Login

`login <id>` signs in to a plugin by opening a **real browser window** so you can complete the
provider's form yourself, including captchas. Requests and cookies made in that window are
captured by upstream's own logic and stored **encrypted** - plugins never receive raw tokens.
Auth survives across processes and is shared with the desktop app's profile.

```bash
grayjay-cli login 35ae969a-a7db-11ed-afa1-0242ac120002   # a window opens; sign in
grayjay-cli plugins list                                 # shows: logged-in
grayjay-cli logout 35ae969a-a7db-11ed-afa1-0242ac120002
```

The command does not just open a window and hope: it waits until the plugin actually reports a
stored login (default 5 minutes, `--wait <ms>` shortens or extends it), polls the plugin state every
200 ms, and closes the window itself if nothing else did, so upstream always gets to finish the
flow. It prints `true` and exits 0 only when the auth is really there; otherwise it prints `false`,
says why on stderr and exits 1. Exit code 2 means the host has no window provider at all
(`GRAYJAY_CLI_NO_WINDOWS=1`), 3 is an upstream API error.

Requests from that window are handed to upstream exactly the way CEF does it - one at a time, in
order, and only once upstream owns the window. That detail is what makes the login deterministic
instead of "usually works"; see [the interceptor contract](docs/ARCHITECTURE.md#the-interceptor-contract-why-delivery-is-serialized).

Chromium is managed by Playwright and lives in `~/.cache/ms-playwright`. Install it once with
whichever of these fits your setup (the revision must match the `Microsoft.Playwright` version
the login module references):

```bash
dotnet tool install --global Microsoft.Playwright.CLI
playwright install chromium

# ...or, if you already have Playwright for Node
npx playwright install chromium
```

| Environment variable | Effect |
| --- | --- |
| `GRAYJAY_CLI_BROWSER_HEADLESS=1` | Run the browser without a display (login pages that need no interaction) |
| `GRAYJAY_CLI_BROWSER=<path>` | Use a specific Chromium/Chrome binary |
| `GRAYJAY_CLI_NO_WINDOWS=1` | Disable the window provider entirely; login/captcha then report the upstream "headless" error |
| `GRAYJAY_CLI_DEBUG=1` | Print full exception details on failure |

## Daemon mode

Booting the engine costs about a second, so repeated commands can share one host:

```bash
grayjay-cli serve                 # prints url + token; stays in the foreground
grayjay-cli --attach plugins list # other terminals reuse it
```

`serve` writes `~/.local/share/Grayjay/cli-daemon.json` (`url`, `token`, `pid`) so `--attach`
can find it; the file is removed on Ctrl+C or `SIGTERM`. Any HTTP client can talk to the same
server by sending the `_token` header, and `serve` also serves Grayjay's own web UI at that
URL - the same SPA the desktop app renders.

## Tests

Three layers plus a repository guard, all local:

```bash
dotnet test tests/Grayjay.Cli.Tests/Grayjay.Cli.Tests.csproj   # 194 in-process tests
tests/command-matrix.sh                                       # every command + option, real engine
tests/login-fixture.sh                                        # login + cookie persistence
```

* **`tests/Grayjay.Cli.Tests`** (xUnit) is the unit and contract layer: argv parsing, the JSON
  readers, the HTTP client (URL building, headers, body, response classification, error mapping)
  against a stub handler, request shapes against a stub Grayjay API (`--all` walks
  `Search/SearchNextPage` and `Home/HomeNextPage` exactly once, `--page-size` reaches
  `HomeLoadLazy`, `--compact` emits one unbroken line), the daemon registry, and the
  window-provider factory. It then boots one real headless host and one real Chromium to cover
  the host bootstrap, the API over the wire, `/ws` packet delivery, and browser cookie capture.
  A Grayjay process can only be bootstrapped once (`StateApp.Startup` refuses a second boot in
  the same process), so the host is shared through a collection fixture and the whole suite runs
  serially.

  ```bash
  dotnet test tests/Grayjay.Cli.Tests/Grayjay.Cli.Tests.csproj
  dotnet test tests/Grayjay.Cli.Tests/Grayjay.Cli.Tests.csproj \
    --filter FullyQualifiedName~CliAppTests          # just the argument/exit-code contract
  ```

* **`tests/command-matrix.sh`** runs *every* command and option against the real engine, the real
  profile and the open internet - search (all result types), home, channel, video, play, comments,
  plugin install/official/install-official/enable/disable/delete, settings (global and per-plugin),
  subscriptions, history, playlists, downloads, `serve`/`--attach`/`--base-url`, the option set,
  and the exit-code contract (0 success, 1 usage/other, 2 login unavailable, 3 API error). Every
  write is paired with a restore, so a passing run leaves the profile as it found it. Takes a few
  minutes because each one-shot command boots the engine.

  ```bash
  CLI_DLL=src/Grayjay.Cli/bin/Release/net8.0/grayjay-cli.dll tests/command-matrix.sh
  GRAYJAY_TEST_SERVER_MODE=1 tests/command-matrix.sh   # also test `serve --server` (binds 11338)
  GRAYJAY_MATRIX_DOWNLOAD=1 tests/command-matrix.sh    # also run one real download
  ```

  The download check is opt-in because it transfers a video into the shared profile and needs a
  plugin that can serve the url. When it runs it deletes what it downloaded through
  `Download/DeleteDownload`, files included, so the profile still ends as it started.

* **`scripts/check-modularity.sh`** guards the repository boundary. It fails if the upstream
  checkout becomes tracked (`grayjay/` must stay git-ignored), if any tracked source declares a
  `Grayjay.ClientServer`, `Grayjay.Engine` or `Grayjay.Desktop` namespace, if a project reference
  points outside the CLI and the cloned tree, if `Grayjay.Cli.Client` gains an assembly reference,
  or if the cloned tree is dirty. All upstream access goes through `ProjectReference` into
  `grayjay/`; nothing is vendored.

  ```bash
  scripts/check-modularity.sh
  ```

* **`tests/login-fixture.sh`** is the end-to-end test for the headline feature. It installs a local
  fixture plugin whose login page sets a session cookie and then continues to a completion URL -
  the shape a real provider has - and asserts that the plugin installs, starts logged out,
  completes the login flow through the Playwright provider, is still logged in **from a separate
  process** (proving the encrypted auth was persisted), and is logged out again cleanly. It runs
  headless, so it needs no display and no human, and is also invoked by the command matrix.

  This test is what exposed the login race that made the CLI lose roughly one login in ten while
  reporting success; the fix and the reasoning are in
  [the interceptor contract](docs/ARCHITECTURE.md#the-interceptor-contract-why-delivery-is-serialized).
  Before it, the login path looked green in manual use and failed in a loop.

## Notes and limitations

* **Shared profile.** The CLI uses upstream's data directory (`~/.local/share/Grayjay`), so
  plugins, settings, SQLite state and auth are shared with a desktop Grayjay install. There is
  deliberately no isolation.
* **YouTube and CEF.** YouTube's plugin generates its BotGuard player token in a browser it
  drives through the engine's `PackageBrowser`, and `PackageBrowser.Process` is set by the CEF
  host, not by the plugin. `Grayjay.Cli.Host` starts the CEF process and assigns it before
  `StateApp.Startup()` loads plugins, so that path runs without the desktop window. Verified on
  Linux x64 with a build that ships the payload: `play` on a YouTube URL resolves a source through
  the YouTube plugin, which logs `Initializing browser`, `Minter Browser Successful`,
  `POT Type Used (player): Video` and `CIPHER SOLVED USING PLAYER SOLUTION`, `video <url>` prints
  the title, uploader and chapters, and CEF's debug log records the navigation and console traffic
  for the run.

  Without the payload the host logs `No browser runtime at ...; plugins that use the engine's
  browser package will refuse their browser-backed calls.` The plugin falls back to its engine-side
  BotGuard, which can still return video details from cached state, but a browser-backed call
  reaches `PackageBrowser.Process ?? throw new InvalidOperationException("Can't use PackageBrowser
  without setting CEF process.")`. Other plugins (e.g. Odysee, PeerTube, Rumble) never use the
  browser package and work fully in either build.
* **The browser on systems that preload `hardened_malloc`.** CEF brings Chromium's own allocator,
  which assumes it owns `malloc`. Distros that write `hardened_malloc` to `/etc/ld.so.preload`
  replace it for every process (secureblue does), and the browser process the host starts then
  aborts during startup with `free(): invalid size`. When the build ships the browser, the host
  starts it for every command, so it logs `Could not start the CEF browser` each time and
  browser-backed plugin calls fall back to their engine-side path. The CLI's own .NET process is
  unaffected; only the browser child is incompatible.

  The CLI deals with this itself. When `/etc/ld.so.preload` names `hardened_malloc`, and the
  distribution ships the same allocator bypass it uses for its own browser, the CLI starts only
  the browser behind that bypass. Nothing else changes: the engine, the plugins it runs, and the
  CLI process itself all stay under `hardened_malloc`, and the browser gets its own allocator.
  On secureblue the bypass is `with-standard-malloc`, the one it applies to Trivalent, so
  `grayjay-cli play <url>` simply works. `--verbose` reports when the browser is started this way,
  and streams the browser's own output, which otherwise goes to `browser-console.log`. If your system preloads `hardened_malloc` but ships no such bypass, run the command
  through whatever wrapper it does provide, for example
  `with-standard-malloc grayjay-cli play <url>`.
* **Lazy results.** `search` and `home` return placeholder rows immediately and the resolved
  rows arrive over `/ws`; the CLI opens the socket before the request and merges the update.
  `--wait <ms>` bounds how long it waits.
* **Captchas** need the browser window, so they are interactive by design. Only the two
  upstream guards that block headless use (`SourceLogin`, `ShowCaptchaWindow`) are affected by
  `GRAYJAY_CLI_NO_WINDOWS`.
* **One known native flake.** In 65 consecutive `login` runs after the interceptor fix, one
  segfaulted at process teardown (exit 139) *after* printing `true` and persisting the auth; 40
  further runs were clean, and non-browser commands never crashed (20x `api GET`, 12x `version`).
  It looks like a shutdown race in the plugin/V8 or browser teardown rather than command logic, so
  a wrapper script that sees 139 after `login` should treat the login as possibly successful
  instead of blindly retrying.

## Layout

```
grayjay/                  upstream Grayjay.Desktop, pinned + git-ignored (bootstrap.sh)
src/Grayjay.Cli.Client/   typed HTTP + /ws client (no Grayjay references)
src/Grayjay.Cli.Host/     headless bootstrap of StateApp + GrayjayServer
src/Grayjay.Cli.Login/    Playwright-backed IWindowProvider (login/captcha)
src/Grayjay.Cli/          CLI commands and output
scripts/                  bootstrap.sh, native-deps.sh
tests/                    xUnit suite, command matrix, login fixture
docs/ARCHITECTURE.md      design notes
```

Upstream Grayjay is not vendored here; refer to the upstream project for its own licensing.

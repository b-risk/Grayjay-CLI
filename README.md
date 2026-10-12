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
  loopback). The CEF GUI shell, minus CEF.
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

`bootstrap.sh` does three things: clones `Grayjay.Desktop` at a pinned commit into `grayjay/`
(git-ignored, never vendored), initialises its nested submodules, and materialises the
Git-LFS-tracked native binaries (`ffmpeg`, `libcurlshim.so`, `libcurl-impersonate.so`,
`libsteam_api.so`, `FUTO.Updater.Client`) via `scripts/native-deps.sh`. Without that last
step those files would remain 130-byte LFS pointers and media muxing or browser-impersonating
plugin HTTP would fail at runtime.

The build itself downloads nothing: `Directory.Build.props` sets
`JustCefSkipRuntimeDownload=true`, so upstream's ~360 MB CEF bundle is neither fetched nor
shipped (a headless CLI never uses it). Pass `-p:JustCefSkipRuntimeDownload=false` if you
want it.

### A standalone binary

```bash
dotnet publish src/Grayjay.Cli/Grayjay.Cli.csproj -c Release
# ~356 MB: bundled ffmpeg, the Grayjay web UI, and the plugin runtime.
./src/Grayjay.Cli/bin/Release/net8.0/grayjay-cli <command>
```

## Commands

```
grayjay-cli <command> [options]

  version                        CLI + upstream version, data directory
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

  search <query> [--type video|channel|playlist|post] [--all]
  home [--page-size N] [--all]
  channel <url>
  video <url>                    Video details
  play <url>                     Resolve a playable source (SourceAuto)
  comments <url> [--all]
  subscriptions [list] | subscribe <url> | unsubscribe <url> | latest [--all]
  history [--all]
  playlists [list] | get <id>
  downloads sources <url> | downloads list
```

### Global options

| Option | Meaning |
| --- | --- |
| `--json` / `--compact` | Raw JSON output; `--compact` for a single line |
| `--attach` | Reuse a running `serve` daemon instead of booting the engine |
| `--base-url <url> --token <t>` | Talk to any Grayjay server |
| `--server` | With `serve`: bind all interfaces on port 11338 instead of loopback |
| `--window-id <id>` | Window/state identity (default `cli`) |
| `--wait <ms>` | How long to wait for lazy result rows (default 20000) |

Options may appear before or after the subcommand (`--attach plugins list` and
`plugins list --attach` are equivalent). Boolean flags never consume the next argument.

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

```bash
tests/login-fixture.sh
```

An end-to-end test for the headline feature. It installs a local fixture plugin whose login
page sets a session cookie and then continues to a completion URL - the shape a real provider
has - and asserts that the plugin installs, starts logged out, completes the login flow through
the Playwright provider, is still logged in **from a separate process** (proving the encrypted
auth was persisted), and is logged out again cleanly. The browser runs headless, so it needs no
display and no human.

## Notes and limitations

* **Shared profile.** The CLI uses upstream's data directory (`~/.local/share/Grayjay`), so
  plugins, settings, SQLite state and auth are shared with a desktop Grayjay install. There is
  deliberately no isolation.
* **YouTube and CEF.** YouTube's plugin uses BotGuard, which needs a CEF-backed
  `PackageBrowser` (`PackageBrowser.Process`, set only by the CEF desktop shell). Headless,
  YouTube *search* works but YouTube video details/comments fail with
  `Can't use PackageBrowser without setting CEF process.` This matches upstream's headless
  behaviour; other plugins (e.g. Odysee, PeerTube, Rumble) work fully. Building with
  `-p:JustCefSkipRuntimeDownload=false` is the starting point for CEF support.
* **Lazy results.** `search` and `home` return placeholder rows immediately and the resolved
  rows arrive over `/ws`; the CLI opens the socket before the request and merges the update.
  `--wait <ms>` bounds how long it waits.
* **Captchas** need the browser window, so they are interactive by design. Only the two
  upstream guards that block headless use (`SourceLogin`, `ShowCaptchaWindow`) are affected by
  `GRAYJAY_CLI_NO_WINDOWS`.

## Layout

```
grayjay/                  upstream Grayjay.Desktop, pinned + git-ignored (bootstrap.sh)
src/Grayjay.Cli.Client/   typed HTTP + /ws client (no Grayjay references)
src/Grayjay.Cli.Host/     headless bootstrap of StateApp + GrayjayServer
src/Grayjay.Cli.Login/    Playwright-backed IWindowProvider (login/captcha)
src/Grayjay.Cli/          CLI commands and output
scripts/                  bootstrap.sh, native-deps.sh
tests/                    login fixture + end-to-end test
docs/ARCHITECTURE.md      design notes
```

Upstream Grayjay is not vendored here; refer to the upstream project for its own licensing.

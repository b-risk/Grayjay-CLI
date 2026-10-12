# Grayjay CLI - Architecture

Goal: a first-class CLI/headless client for Grayjay that exposes the full feature
set (plugins, plugin settings, login, persistent cookies/auth, the whole REST API,
video details, playback sources, comments, search, channels, downloads, ...)
without reimplementing any Grayjay functionality.

## The key insight

Grayjay already *is* a client/server application. `Grayjay.Desktop` contains:

- `Grayjay.ClientServer` - an ASP.NET Core app (`Microsoft.NET.Sdk.Web`) exposing a
  complete REST API (`Controllers/*`) + WebSocket (`/ws`). It owns plugins,
  settings, SQLite persistence and encrypted authentication storage.
- `Grayjay.Engine` - the plugin runtime (ClearScript/V8, plugin JS, models, pagers).
- `Grayjay.Desktop.CEF` - a thin GUI shell (Cef/JustCef) that hosts `GrayjayServer`
  and renders `Grayjay.Desktop.Web` (a React SPA that talks to the REST API).

The "CLI" therefore does **not** need a new engine. It needs:

1. a headless host that boots `StateApp` + `GrayjayServer` (the CEF shell minus CEF), and
2. a command surface (one-shot subcommands + a `serve` daemon) that drives the
   existing REST API, and
3. one genuinely missing piece: a headless **`IWindowProvider`** so plugin **login**
   works without a GUI webview.

Everything else is reused as a referenced dependency. No Grayjay source is copied
into this repository; upstream is fetched pinned by `scripts/bootstrap.sh`.

## Why upstream blocks headless today

`Grayjay.Desktop.CEF/Program.cs` accepts `--headless` / `--server` but refuses to
start unless `--ignore-security` is passed:

    "Headless and Server mode have temporarily been disabled due to security reasons"

and `StatePlugins.AuthenticatePlugin` / `SourcesController.SourceLogin` /
`StateUI` (captcha) throw `NotImplementedException("Running headless, ...")`
when `GrayjayServer.Instance.WindowProvider == null`.

So the only real gap is: provide a `WindowProvider` that works without a GUI.

## Component layout (this repo)

    grayjay/                     upstream, pinned, git-ignored (bootstrap.sh)
    src/
      Grayjay.Cli.Client/        standalone typed HTTP client for the Grayjay REST
                                 API. No dependency on Grayjay assemblies. Reusable
                                 by scripts/other languages.
      Grayjay.Cli.Host/          boots StateApp + GrayjayServer headless; the only
                                 project (with Login) that references upstream.
      Grayjay.Cli.Login/         PlaywrightWindowProvider: IWindowProvider backed by
                                 headless Chromium; feeds upstream's own auth
                                 capture + encrypted storage logic.
      Grayjay.Cli/              the CLI: argument parsing, commands, output.
    scripts/                    bootstrap / native deps / build / run
    docs/

Runtime flow (one-shot):

    join → restore echo → boot StateApp → construct GrayjayServer(headless, token)
      → start Kestrel on loopback → run command (HTTP against localhost)
      → dispose → exit

`serve` keeps the same host alive and prints the base URL + token; the CLI then
talks to it (and any other client can too, using `_token`).

## Auth / login model (upstream, reused verbatim)

Plugins declare an `authentication` block (loginUrl, completionUrl, loginButton,
cookiesToFind, domainHeadersToFind, userAgent, allowedDomains). On login the host
opens the login URL in an interceptor window, watches outgoing request
headers/cookies, and when the requirements are met stores them **encrypted**
(plugins never receive raw tokens). The CLI swaps the CEF interceptor window for a
Playwright-driven Chromium that replays the same event stream, so upstream's
`AuthenticatePlugin` logic and encrypted store are used unchanged.

Known limitation: interactive captchas (StateUI) still need a human; Playwright can
surface the page for manual solving, tracked as a follow-up.

## Persistence

Upstream `Directories.cs` resolves the data dir to `~/.local/share/Grayjay`
(Linux, XDG-aware). The CLI uses the same directory, so plugins, settings, SQLite
state and encrypted auth are shared with a desktop install ("shared profile").

## The login module (the one new component upstream lacks)

`Grayjay.Cli.Login/PlaywrightWindowProvider.cs` implements upstream's
`IWindowProvider`/`IWindow` with Playwright. Only two call sites matter, and both are
guarded by `WindowProvider == null` upstream:

    StatePlugins.AuthenticatePlugin / SourcesController.SourceLogin   (login)
    StateUI.ShowCaptchaWindow                                        (captcha)

Both use `CreateInterceptorWindowAsync`, which is implemented as:

    launch Chromium (lazy, one browser for the process)
      → new context with user agent / viewport / mobile emulation
      → page.Request += capture request headers (AllHeadersAsync - needed for `cookie`)
        → hand an InterceptorRequest to upstream's synchronous handler on a worker thread
      → navigate to the login URL

Everything downstream - matching `completionUrl`, collecting `cookiesToFind` /
`headersToFind` / `domainHeadersToFind`, and writing the encrypted record - is
upstream code, unchanged. Window close uses a single-raise `OnClosed`.

Verified end to end by `tests/login-fixture.sh`: a local fixture plugin's login page
sets a cookie and continues to the completion URL; the CLI reports the plugin
logged-in from a *separate process* afterwards, and the stored record on disk starts
with upstream's `ENC:` marker.

`GRAYJAY_CLI_NO_WINDOWS=1` returns no provider, restoring upstream's headless errors.

## Native dependencies and Git LFS

Upstream tracks a few binaries in Git LFS (`Grayjay.ClientServer/deps/<rid>/`).
A plain clone or rsync leaves 130-byte pointer files, which would break media muxing
and browser-impersonating plugin HTTP at runtime. `scripts/native-deps.sh` reads the
pointers, asks the repository's LFS batch endpoint for the objects, downloads them and
verifies each sha256:

    ffmpeg, libcurlshim.so, libcurl-impersonate.so                    (needed)
    libsteam_api.so, FUTO.Updater.Client                              (--all)

`bootstrap.sh` runs it over the host RID (Linux x64/arm64).

## Build footprint: CEF is excluded

`JustCef.csproj` downloads and extracts a ~360 MB CEF bundle and declares all of it as
`Content`, so it flows into the output of every project that references it - including
a headless CLI that never uses CEF. `Directory.Build.props` at the repo root sets
`JustCefSkipRuntimeDownload=true`, which is inherited by the pinned upstream checkout
(`src/Directory.Build.props` imports the same file so both trees share one source of
truth). With the flag honoured, `PrepareJustCefNative` never runs, the bundle is not
downloaded and no `cef/` payload is declared. The result: build output ~415 MB and
publish ~356 MB, instead of ~1.3 GB.

`PackageBrowser.Process` therefore stays unset, which is why the YouTube plugin cannot
use BotGuard headless (see the README's limitations).

## Lazy pagers over /ws

`search` and `home` are lazy: the HTTP call returns placeholder rows plus a `pagerID`,
and resolved rows arrive as a `PagerUpdated` packet on `/ws` whose `payload` is the
whole merged result set. `Grayjay.Cli.Client/GrayjayEventStream.cs` opens the socket
*before* the request, matches packets by `pagerID`, and replaces results on each update
until the pager resolves. This is the same path the web UI uses, which is why results
match the desktop app rather than being approximated.

## Argument parsing

Options are parsed independently of position, but only options that take a value may
consume the next token (`ParsedOptions.ValueOptions`). A boolean flag such as `--attach`
must never swallow the following argument, otherwise `--attach plugins list` would parse
`plugins` as the flag's value and run a different command.


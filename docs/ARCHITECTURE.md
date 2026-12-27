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

1. a headless host that boots `StateApp` + `GrayjayServer` (the CEF shell minus the window), and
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

The token is a header (`TokenMiddleware` reads `_token` only, never a query param), which
a media player cannot always send - VLC has no option for an arbitrary header at all. So
`serve --no-token` boots the server with `tokenSecurity: false` for that case: the playback
url (and every other endpoint) then answers a headerless request. It is deliberate and
bounded: the default listener is loopback-only, and `serve` warns when it is combined with
`--server`, which would put the untoken'd API on every interface.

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
        → hand an InterceptorRequest to upstream's handler through a one-at-a-time queue
      → navigate to the login URL

Everything downstream - matching `completionUrl`, collecting `cookiesToFind` /
`headersToFind` / `domainHeadersToFind`, and writing the encrypted record - is
upstream code, unchanged. Window close uses a single-raise `OnClosed`.

### The interceptor contract (why delivery is serialized)

CEF hands intercepted requests to that handler synchronously, one at a time, on the
browser thread - and only once the caller has the window. Upstream's handler depends on
both: it accumulates `urlFound` and the header/cookie maps in plain local variables with
no synchronization, and it only *stores* the captured auth from the `OnClosed` handler
that upstream subscribes after `CreateInterceptorWindowAsync` returns.

Playwright reports requests on thread-pool threads, so the natural implementation (one
`Task.Run` per request) delivers them concurrently and out of order - and two in-flight
reports then race on `urlFound`, where a stale `false` can overwrite the `true` that
matched `completionUrl`. Upstream concludes "not logged in" and drops a capture it had
already collected: roughly one lost login in ten, with a trace that looks perfect.
`InterceptorFeed` restores CEF's contract instead:

    queue each request in the order the page made it
      → each delivery awaits the one before it (no overlap, no reordering)
      → and waits for the caller's `OnClosed` subscription (it owns the window) first

Provider-side only; upstream stays unmodified. `PlaywrightWindowProviderTests` pins the
contract (nothing is reported before ownership; reports arrive in request order).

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

The bootstrap clears the LFS filter commands for its own `git` calls (`-c filter.lfs.process=`,
`-c filter.lfs.smudge=`, `-c filter.lfs.clean=`, `-c filter.lfs.required=false`). That keeps two
machines working that would otherwise fail: one with no `git-lfs` at all, and one whose
`~/.gitconfig` still points at a `git-lfs` that has since been removed. Both used to abort the
checkout part way through, which is worse than it sounds, because the abort lands before the
submodules are initialised and the build then fails on types that live in them. With the filters
cleared the checkout always completes and leaves the pointer files, which is exactly the input
`native-deps.sh` expects.

## Build footprint: CEF is opt-in

`JustCef.csproj` downloads and extracts a ~360 MB CEF bundle and declares all of it as
`Content`, so it flows into the output of every project that references it. `Directory.Build.props`
at the repo root sets `JustCefSkipRuntimeDownload=true`, which is inherited by the pinned upstream
checkout (`src/Directory.Build.props` imports the same file so both trees share one source of
truth). With the flag honoured, `PrepareJustCefNative` never runs, the bundle is not downloaded
and no `cef/` payload is declared. The result: publish ~356 MB instead of ~784 MB. Of the larger
publish, `cef/` is 362 MB, `wwwroot/` 68 MB and `ffmpeg` 77 MB, and a browser-carrying build
output (`bin/Release/net8.0`) is ~1.2 GB.

That publish figure is the reason `Grayjay.Cli.csproj` declares `wwwroot/` itself. Upstream is a
Web SDK project and marks the folder `CopyToPublishDirectory`, but the SDK carries
`CopyToOutputDirectory` items across project references and not publish ones, so upstream's
`wwwroot/` reached `bin/` and no publish at all. A published CLI would start, look for the folder
next to the executable, and stop there.

`-p:JustCefSkipRuntimeDownload=false` builds the other way. The bundle lands in `cef/` next to
the application, which is the first path `JustCefProcess` searches for the native host. When that
directory is present, `CefRuntime` starts the process and assigns `PackageBrowser.Process` before
`StateApp.Startup()` loads plugins, passing the same arguments in the same order as upstream's
desktop shell. On Linux it retries with `--no-sandbox` when the sandboxed start is not ready
within 30 seconds or exits. Without `cef/`, the host logs one line and behaves as it always has:
`PackageBrowser.Process` stays unset and only browser-backed plugin calls fail.

The property controls both download and copy, so a build without it removes `cef/` from the
output directory that an earlier flagged build produced. Build with the property last, or rebuild
before running a browser-backed command.

### Where the browser's output goes

The native host announces its command line with a bare `printf` and Chromium adds GTK and GLib
diagnostics on the same handles, and both inherit this process's. `CefRuntime` points those handles
somewhere else for the span of `JustCefProcess.Start` (`BrowserStdio`): stdout joins stderr, so the
result stream stays parseable, and stderr goes to `browser-console.log` in the data directory
unless `--verbose` asks for it on the terminal. Children keep the descriptors they were forked
with, which is why redirecting across the spawn also covers every helper the browser starts later.
The line upstream logs when it receives the exit notification (`Exit received.`, from `ipc.cc`) is
part of that stream: it is the orderly shutdown our own `CefProcess.Dispose()` asks for, after the
result has been printed, and it is not a crash.

### One place decides how much of the log is shown

`ConsoleLogGate` sits between the engine's console writer and the terminal. Warnings and errors
pass; everything below them is dropped unless `--verbose` was given, and Grayjay's own setting can
only lower the level further. Upstream leaves two things unfiltered that would otherwise reach the
terminal on every release run: its bootstrap logger, which owns the console until the settings are
read and always writes at Verbose, and the cancellation it reports through a bare `Console.WriteLine`
when `LoadFromSettings` replaces it. The gate is installed before that first settings read for
exactly that reason. Lines that carry no level are never dropped, since nothing says which level
they were meant for.

## Lazy pagers over /ws

`search` and `home` are lazy: the HTTP call returns placeholder rows plus a `pagerID`,
and resolved rows arrive as a `PagerUpdated` packet on `/ws` whose `payload` is the
whole merged result set. `Grayjay.Cli.Client/GrayjayEventStream.cs` opens the socket
*before* the request, matches packets by `pagerID`, and replaces results on each update
until the pager resolves. This is the same path the web UI uses, which is why results
match the desktop app rather than being approximated.

## Downloads

Upstream splits a download into two calls that have to share one host process:
`Download/LoadDownloadSources` resolves a url, stores the chosen sources in a single static
slot and returns an id, and `Download/Download` reads that slot by id and starts the
transfer. The transfer itself runs inside the host process, so a one-shot command that
returned straight away would stop it. `download` therefore waits by default, reports
progress, and prints every file that landed. `--detach` exists for the daemon case, where
`serve` or `--attach` keeps a process alive to finish the transfer. Adaptive sources stay
separate: one download can produce a video file and an audio file, and the desktop app plays
them as a pair.

A download is identified by the whole platform id, plugin included, because two plugins can
report the same value for different videos. The two lists also shape it differently:
`GetDownloading` nests the video under `Video`, while `GetDownloaded` puts the same fields at
the top level and gives the entry its own `Video` that holds only sources and has no id, so
matching against the finished list has to use the entry itself. Upstream moves an entry
through `VALIDATING` and `FINALIZING` after it leaves the in-progress list, which is why the
command keeps looking in the finished list for a moment before it reports a failure.

## Argument parsing

Options are parsed independently of position, but only options that take a value may
consume the next token (`ParsedOptions.ValueOptions`). A boolean flag such as `--attach`
must never swallow the following argument, otherwise `--attach plugins list` would parse
`plugins` as the flag's value and run a different command.

## Testing

Three layers, each covering what the ones below cannot:

| Layer | Where | Covers |
| --- | --- | --- |
| Unit / contract | `tests/Grayjay.Cli.Tests` (xUnit) | argv parsing, JSON readers, the HTTP client against a stub `HttpMessageHandler`, request shapes against a stub Grayjay API (`--all` pagination, `--page-size` transmission, `--compact` single-line output), the daemon registry, the window-provider factory, `CliApp` usage/exit codes |
| Integration | same assembly, `[Collection("grayjay-host")]` | one real headless host + real Chromium: `GrayjayHost.StartAsync`/`DisposeAsync`, the API over the wire, token rejection, the SPA fallback, `/ws` packet delivery, cookie capture, live read-only commands |
| End to end | `tests/command-matrix.sh`, `tests/login-fixture.sh` | every command and option against the real engine, profile and network, plus the browser login flow |

Two upstream properties shape this:

* **One boot per process.** `StateApp.Startup()` throws `Connection already set` if it runs
  twice, so the test process may bootstrap exactly one engine. The host is therefore a
  collection fixture shared by every live test, and commands that need a live server are
  driven through `--base-url` against that single host. `GrayjayHost.DisposeAsync` is
  verified during fixture teardown, where ordering is deterministic.
* **State is real.** The tests use the user's actual profile (plugins, settings, the daemon
  registry), so each test backs up and restores what it touches, and `DisableTestParallelization`
  is set assembly-wide because several tests mutate process environment variables.

The suite caught three real defects while it was written, all fixed: `GrayjayApiClient`
mutated `HttpClient.Timeout` even on a caller-supplied client that had already sent a request
(`InvalidOperationException`); `grayjay-cli --help` printed usage as an *error* on stderr and
exited 1; and `DaemonRegistry.TryLoad` treated an entry with a missing/zero pid as live, because
`Process.GetProcessById(0)` does not throw on Linux.

The command matrix then caught two more of a different kind, both fixed: the usage text advertised
`--all` for `search` and `home` while both commands silently returned only the first page (they
now flatten through `Search/SearchNextPage` and `Home/HomeNextPage`, with fake-server request
tests pinning the exact calls).

The download command surfaced two more, both from pinning the wire shape instead of assuming it.
The finished entry was matched with the in-progress shape and so was never found: `GetDownloaded`
returns the id at the top level and gives the entry a `Video` that holds only sources, so
`entry.Video.id` is null and the match has to use the entry itself. And progress lines leaked into
`--json` stdout, which would have broken anything parsing that output; the request-shape tests now
parse the command's whole stdout to keep it machine-readable.

The last defect was the login flake, and it took the interceptor trace to find: `tests/login-fixture.sh`
failed about one run in six with a capture that *looked* complete. Instrumenting upstream's handler
locally (temporarily - the pinned checkout stays clean) showed the same completion URL compared byte
for byte equal and still coming out `urlFound == false`, which is only possible with a data race: our
provider reported requests concurrently, upstream's handler assumed CEF's one-at-a-time delivery.
Fixed in `PlaywrightWindowProvider` (see [the interceptor contract](#the-interceptor-contract-why-delivery-is-serialized));
65 consecutive login runs afterwards stored the auth every time, where the same harness previously
lost one in ten. Two CLI-side guards remain on top: `login` waits for the plugin state upstream
writes *after* the flow (`hasLoggedIn`), and closes a window upstream never closed, so the command
cannot exit "successfully" with the auth unstored.

One known flake is left and it is not ours to fix: of those 65 login runs, one segfaulted at process
teardown (exit 139) *after* printing `true` and persisting the auth. It never reproduced in a further
40 runs, and non-browser commands (20x `api GET`, 12x `version`) never crashed, so it is a native
shutdown race in the plugin/V8 or browser teardown path rather than a command-logic defect. A retry
loop should treat 139 as "the command may have succeeded"; the matrix and fixture assert exit codes
strictly and have not hit it since.


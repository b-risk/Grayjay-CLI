using Grayjay.ClientServer.Constants;
using Grayjay.ClientServer.Settings;
using JustCef;
using System.ComponentModel;
using System.Runtime.InteropServices;

using PocLogger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.Cli.Host;

/// <summary>
/// Starts Grayjay's CEF-backed browser process and hands it to the engine, which is what
/// browser-backed plugins need.
///
/// A plugin reaches the browser through the engine's <c>browser</c> package
/// (<c>Grayjay.Engine.Packages.PackageBrowser</c>). That package stays unusable until its
/// static <c>Process</c> field holds a running <see cref="JustCefProcess"/>, and while
/// nothing sets it, every browser call fails with "Can't use PackageBrowser without
/// setting CEF process." The official YouTube plugin uses it for video details and sources,
/// which is why those calls never completed in a headless host.
///
/// Upstream's desktop shell (<c>Grayjay.Desktop.CEF/Program.cs</c>) starts a CEF process and
/// assigns it before plugins load. This does the same, without the window: same start
/// arguments, same order - sandbox first, <c>--no-sandbox</c> if it cannot come up.
///
/// Nothing is downloaded here. The native runtime ships next to the application under
/// <c>cef/</c>, which the build fetches when it passes <c>-p:JustCefSkipRuntimeDownload=false</c>
/// (see README). A build without it has no browser, and says so in the log.
/// </summary>
public static class CefRuntime
{
    /// <summary>How long to give the sandboxed start before retrying without the sandbox.</summary>
    private static readonly TimeSpan SandboxedReadyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Upstream waits this long for a timed-out process to actually exit before retrying.</summary>
    private static readonly TimeSpan TimedOutProcessExitDelay = TimeSpan.FromSeconds(6);

    /// <summary>
    /// The native browser host, at the first location JustCef searches. JustCef also probes
    /// the assembly and process directories, so the runtime works from any of them.
    /// </summary>
    public static string NativeExecutablePath => Path.Combine(
        AppContext.BaseDirectory,
        "cef",
        OperatingSystem.IsWindows() ? "justcefnative.exe" : "justcefnative");

    /// <summary>True when this build ships the native runtime and can offer a browser.</summary>
    public static bool IsAvailable => File.Exists(NativeExecutablePath);

    /// <summary>
    /// Where the browser process's own output goes when it is not streamed to the terminal. The
    /// native host and Chromium write it; it sits next to the CLI's own log.
    /// </summary>
    public static string BrowserOutputLogPath => Path.Combine(Directories.Base, "browser-console.log");

    /// <summary>
    /// Upstream's escape hatches that apply to a plain host process: its own environment
    /// variable and its own setting. Everything else (an AppArmor policy, restrictive user
    /// namespaces, running as root) shows up as a sandbox start that never becomes ready,
    /// which <see cref="TryStartAsync"/> answers by starting without the sandbox.
    /// </summary>
    public static bool IsSandboxDisabled
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("GRAYJAY_NO_SANDBOX");
            if (!string.IsNullOrEmpty(env) && env != "0")
                return true;

            try
            {
                if (GrayjaySettings.Instance.Browser.DisableSandbox)
                    return true;
            }
            catch (Exception ex)
            {
                // Settings come from the profile on disk; a missing or unreadable profile
                // must not decide this.
                PocLogger.w(nameof(CefRuntime), "Could not read the browser sandbox setting: " + ex.Message);
            }

            return false;
        }
    }

    /// <summary>
    /// Starts the browser process, or returns null when this build has no runtime or the
    /// process will not start. Browser-backed plugins are optional: a host without a browser
    /// serves everything else, which is also how upstream's server mode behaves.
    /// </summary>
    /// <param name="verbose">
    /// Stream the browser's own output to this terminal instead of sending it to
    /// <see cref="BrowserOutputLogPath"/>.
    /// </param>
    public static async Task<JustCefProcess?> TryStartAsync(bool verbose, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            PocLogger.i(nameof(CefRuntime),
                $"No browser runtime at '{NativeExecutablePath}'; plugins that use the engine's browser package " +
                "will refuse their browser-backed calls. Build with -p:JustCefSkipRuntimeDownload=false to include it.");
            return null;
        }

        string rootCachePath = Path.Combine(Directories.Base, "cef_cache");
        bool useSandbox = !IsSandboxDisabled;
        string startArgs = BuildStartArgs(rootCachePath, useSandbox);

        PocLogger.i(nameof(CefRuntime),
            $"Starting the CEF browser process (sandbox={(useSandbox ? "on" : "off")}, cache='{rootCachePath}').");

        try
        {
            var cef = await StartWithSandboxFallbackAsync(
                startArgs,
                canFallback: OperatingSystem.IsLinux() && useSandbox,
                verbose,
                cancellationToken).ConfigureAwait(false);

            PocLogger.i(nameof(CefRuntime), "CEF browser process is ready.");
            return cef;
        }
        catch (Exception ex)
        {
            var hint = verbose ? "" : $" The browser's own output is in '{BrowserOutputLogPath}'.";
            PocLogger.w(nameof(CefRuntime),
                "Could not start the CEF browser process; browser-backed plugins will be unavailable." + hint, ex);
            return null;
        }
    }

    /// <summary>
    /// The start arguments upstream passes, in the same order and with the same switch
    /// placement. Sandbox off means the switch belongs in the arguments; Windows and macOS
    /// always use the alloy window style and never carry a sandbox switch, and Wayland leaves
    /// the window style at its default.
    /// </summary>
    public static string BuildStartArgs(string rootCachePath, bool useSandbox, bool isWayland, bool isWindowsOrMacOS)
    {
        string rootCacheDirCmd = "--root-cache-path=\"" + rootCachePath + "\" ";
        string sandboxArg = useSandbox ? "" : "--no-sandbox ";

        if (isWindowsOrMacOS)
            return "--use-alloy-style " + rootCacheDirCmd;

        if (isWayland)
            return sandboxArg + rootCacheDirCmd;

        return "--use-alloy-style " + sandboxArg + rootCacheDirCmd;
    }

    /// <summary>Builds the start arguments for this process's environment.</summary>
    public static string BuildStartArgs(string rootCachePath, bool useSandbox) => BuildStartArgs(
        rootCachePath,
        useSandbox,
        isWayland: Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") != null,
        isWindowsOrMacOS: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());

    private static async Task<JustCefProcess> StartWithSandboxFallbackAsync(
        string startArgs,
        bool canFallback,
        bool verbose,
        CancellationToken cancellationToken)
    {
        if (!canFallback)
            return await StartAsync(startArgs, readyTimeout: null, verbose, cancellationToken).ConfigureAwait(false);

        try
        {
            return await StartAsync(startArgs, SandboxedReadyTimeout, verbose, cancellationToken).ConfigureAwait(false);
        }
        catch (JustCefStartupException e) when (e.Failure == JustCefStartupFailure.Unknown)
        {
            PocLogger.w(nameof(CefRuntime),
                $"CEF failed to start with the sandbox enabled (exit code {e.ExitCode}); retrying without it.", e);
        }
        catch (TimeoutException e)
        {
            PocLogger.w(nameof(CefRuntime),
                "CEF did not become ready with the sandbox enabled; retrying without it.", e);
            await Task.Delay(TimedOutProcessExitDelay, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception e)
        {
            PocLogger.w(nameof(CefRuntime),
                "CEF could not be launched with the sandbox enabled; retrying without it.", e);
        }

        PocLogger.i(nameof(CefRuntime), "Starting the CEF browser process without the sandbox.");
        return await StartAsync("--no-sandbox " + startArgs, readyTimeout: null, verbose, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JustCefProcess> StartAsync(string startArgs, TimeSpan? readyTimeout, bool verbose, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;

        // hardened_malloc is preloaded on some Linux systems and Chromium cannot load under it,
        // so start the browser behind the wrapper that keeps the allocator out of it. The CLI
        // itself stays under hardened_malloc; see MallocExemption.
        var launcher = MallocExemption.BrowserLauncher();
        if (launcher != null)
            PocLogger.i(nameof(CefRuntime), $"Starting the browser through {launcher}; hardened_malloc is preloaded.");

        for (int attempt = 1; ; attempt++)
        {
            var cef = new JustCefProcess();
            if (launcher != null)
                cef.LauncherPath = launcher;
            try
            {
                // The browser's own output is not this terminal's to print: the native host
                // announces its command line with a bare printf, and Chromium adds GTK and GLib
                // diagnostics on the same handles, which it inherits. They are pointed elsewhere
                // for the span of the spawn; --verbose streams them here instead. See BrowserStdio.
                using (BrowserStdio.ForSpawn(verbose))
                    cef.Start(startArgs);

                await WaitForReadyAsync(cef, readyTimeout, cancellationToken).ConfigureAwait(false);
                return cef;
            }
            catch (JustCefStartupException e) when (e.Failure != JustCefStartupFailure.Unknown && attempt < maxAttempts)
            {
                PocLogger.w(nameof(CefRuntime), $"CEF startup attempt {attempt} failed ({e.Failure}); retrying.", e);
                cef.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                cef.Dispose();
                throw;
            }
        }
    }

    private static async Task WaitForReadyAsync(JustCefProcess cef, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (timeout == null)
        {
            await cef.WaitForReadyAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout.Value);
        try
        {
            await cef.WaitForReadyAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"CEF did not become ready within {timeout.Value.TotalSeconds} seconds.");
        }
    }

    /// <summary>
    /// Points the browser process's standard handles at its own log for the span of a spawn, then
    /// puts them back.
    ///
    /// The native host announces its command line with a bare <c>printf</c> and Chromium writes GTK
    /// and GLib diagnostics to the same stream, and both inherit this process's handles. Children
    /// keep the descriptors they are forked with, so redirecting across the spawn is enough to keep
    /// every helper the browser starts later off the terminal too. See
    /// <c>JustCef/native/src/main_linux.cc</c>.
    ///
    /// Standard output always moves to stderr rather than to this process's stdout, so results stay
    /// parseable even in a verbose run. Standard error goes to <see cref="BrowserOutputLogPath"/>,
    /// except under <c>--verbose</c>, which leaves it alone so the browser's output is streamed.
    /// Windows is left alone entirely: its native path logs through CEF's own leveled logger in a
    /// helper process rather than printing from the host.
    /// </summary>
    private sealed class BrowserStdio : IDisposable
    {
        private static bool _logStarted;

        private readonly int _savedStdout;
        private readonly int _savedStderr;
        private readonly FileStream? _log;

        private BrowserStdio(int savedStdout, int savedStderr, FileStream? log)
        {
            _savedStdout = savedStdout;
            _savedStderr = savedStderr;
            _log = log;
        }

        public static BrowserStdio ForSpawn(bool verbose)
        {
            if (OperatingSystem.IsWindows())
                return new BrowserStdio(-1, -1, null);

            try
            {
                int savedStdout = dup(1);
                int savedStderr = dup(2);
                if (savedStdout < 0 || savedStderr < 0)
                {
                    if (savedStdout >= 0)
                        _ = close(savedStdout);
                    if (savedStderr >= 0)
                        _ = close(savedStderr);
                    return new BrowserStdio(-1, -1, null);
                }

                FileStream? log = null;
                if (!verbose)
                {
                    log = OpenLog();
                    if (log != null && dup2((int)log.SafeFileHandle.DangerousGetHandle(), 2) < 0)
                    {
                        log.Dispose();
                        log = null;
                    }
                }

                // Everything the browser prints is diagnostics, so stdout joins stderr and the
                // terminal's stdout stays reserved for results.
                if (dup2(2, 1) < 0)
                {
                    _ = dup2(savedStderr, 2);
                    log?.Dispose();
                    _ = close(savedStdout);
                    _ = close(savedStderr);
                    return new BrowserStdio(-1, -1, null);
                }

                return new BrowserStdio(savedStdout, savedStderr, log);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                // No libc to borrow. Leaving the handles alone only costs a noisier stream;
                // failing the start over it would cost the browser.
                PocLogger.w(nameof(CefRuntime),
                    "Could not separate the browser's output from this terminal's; native diagnostics may appear here.", e);
                return new BrowserStdio(-1, -1, null);
            }
        }

        public void Dispose()
        {
            try
            {
                if (_savedStderr >= 0)
                    _ = dup2(_savedStderr, 2);
                if (_savedStdout >= 0)
                    _ = dup2(_savedStdout, 1);
                if (_savedStdout >= 0)
                    _ = close(_savedStdout);
                if (_savedStderr >= 0)
                    _ = close(_savedStderr);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                // The redirect never took effect, so there is nothing to put back.
                PocLogger.w(nameof(CefRuntime), "Could not restore this terminal's streams after the browser start.", e);
            }
            finally
            {
                _log?.Dispose();
            }
        }

        private static FileStream? OpenLog()
        {
            try
            {
                Directory.CreateDirectory(Directories.Base);

                // One log per run: the first spawn of a run starts it over, later attempts append to
                // what the earlier ones wrote.
                var mode = _logStarted ? FileMode.Append : FileMode.Create;
                _logStarted = true;
                return new FileStream(BrowserOutputLogPath, mode, FileAccess.Write, FileShare.ReadWrite);
            }
            catch (Exception e)
            {
                PocLogger.w(nameof(CefRuntime),
                    $"Could not open '{BrowserOutputLogPath}' for the browser's output; it will share stderr.", e);
                return null;
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int dup(int oldfd);

        [DllImport("libc", SetLastError = true)]
        private static extern int dup2(int oldfd, int newfd);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);
    }
}

// Each upstream assembly has its own LogLevel enum (same ordering, None=0 .. Debug=5).
// We funnel all of them into Grayjay's central logger (Grayjay.Desktop.POC.Logger) so
// output is unified - exactly like the CEF shell (Grayjay.Desktop.CEF/Program.cs) does.
//
// Note: upstream's central logger writes to the console directly (and, in DEBUG builds,
// at Verbose level). A CLI must keep stdout reserved for machine-readable results, so
// the executable redirects Console.Out to stderr before boot (see Grayjay.Cli/Program.cs)
// and ConsoleLogGate then holds that stream to the level this run asked for - warnings and
// errors by default, everything under --verbose. The file log follows Grayjay's own settings
// (~/.local/share/Grayjay/log.txt), and --verbose raises it too.
using Grayjay.ClientServer.Settings;
using PocLogLevel = Grayjay.Desktop.POC.LogLevel;
using PocLogger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.Cli.Host;

public static class GrayjayLogging
{
    private static readonly object Gate = new();
    private static ConsoleLogGate? _consoleGate;
    private static bool _initialized;

    /// <summary>
    /// Puts the console gate in place, as early as the command line is understood.
    ///
    /// This runs before anything reads the settings, because reading them is what constructs
    /// upstream's bootstrap logger, and that logger writes at Verbose whatever the settings say.
    /// It also runs for commands that never boot the host: <c>version</c> reads the settings on its
    /// own, and with the gate installed only there its two startup entries still reached the
    /// terminal. Installing twice is a no-op, so whichever entry point comes first wins and the
    /// later one reuses the same gate.
    /// </summary>
    /// <param name="verbose">
    /// Show everything the engine logs on this terminal for this run
    /// (<c>grayjay-cli --verbose</c>). Without it the terminal carries warnings and errors.
    /// </param>
    public static void InstallConsoleGate(bool verbose)
    {
        lock (Gate)
        {
            _consoleGate ??= ConsoleLogGate.Install(verbose, (int)PocLogLevel.Warning);
        }
    }

    /// <param name="verbose">
    /// Show everything the engine logs on this terminal for this run
    /// (<c>grayjay-cli --verbose</c>). Without it the terminal carries warnings and errors.
    /// </param>
    public static void Initialize(bool verbose = false)
    {
        lock (Gate)
        {
            if (_initialized)
                return;

            InstallConsoleGate(verbose);
            var console = _consoleGate!;

            // Upstream takes the console and file level from one shared setting when it loads,
            // and exposes no setter afterwards. So --verbose is applied by loading with the level
            // raised and then putting the setting back: the loaded logger keeps the raised level,
            // and a later save cannot persist it to settings.json.
            var savedLevel = 0;
            if (verbose)
            {
                savedLevel = GrayjaySettings.Instance.Logging.LogLevel;
                GrayjaySettings.Instance.Logging.LogLevel = (int)PocLogLevel.Verbose;
            }

            try
            {
                // Reads ~/.local/share/Grayjay/settings.json (creates defaults) and points the
                // logger at ~/.local/share/Grayjay/log.txt.
                PocLogger.LoadFromSettings();
            }
            finally
            {
                if (verbose)
                    GrayjaySettings.Instance.Logging.LogLevel = savedLevel;
            }

            // Now that the setting has been read, the gate can follow it. The shared setting may
            // lower this terminal below warnings, but it cannot raise it: a Verbose setting
            // belongs to the desktop client, and --verbose is how this terminal is raised.
            if (!verbose)
                console.SetLevel(Math.Min(GrayjaySettings.Instance.Logging.LogLevel, (int)PocLogLevel.Warning));

            FUTO.MDNS.Logger.WillLog = level => PocLogger.WillLog((PocLogLevel)(int)level);
            FUTO.MDNS.Logger.LogCallback = (level, tag, message, ex) => PocLogger.Log((PocLogLevel)(int)level, tag, message, ex);

            Grayjay.Engine.Logger.WillLog = level => PocLogger.WillLog((PocLogLevel)(int)level);
            Grayjay.Engine.Logger.LogCallback = (level, tag, message, ex) => PocLogger.Log((PocLogLevel)(int)level, tag, message, ex);

            JustCef.Logger.WillLog = level => PocLogger.WillLog((PocLogLevel)(int)level);
            JustCef.Logger.LogCallback = (level, tag, message, ex) => PocLogger.Log((PocLogLevel)(int)level, tag, message, ex);

            SyncShared.Logger.WillLog = level => PocLogger.WillLog((PocLogLevel)(int)level);
            SyncShared.Logger.LogCallback = (level, tag, message, ex) => PocLogger.Log((PocLogLevel)(int)level, tag, message, ex);

            _initialized = true;
        }
    }
}

// Each upstream assembly has its own LogLevel enum (same ordering, None=0 .. Debug=5).
// We funnel all of them into Grayjay's central logger (Grayjay.Desktop.POC.Logger) so
// output is unified - exactly like the CEF shell (Grayjay.Desktop.CEF/Program.cs) does.
//
// Note: upstream's central logger writes to the console directly (and, in DEBUG builds,
// at Verbose level). A CLI must keep stdout reserved for machine-readable results, so
// the executable redirects Console.Out to stderr before boot (see Grayjay.Cli/Program.cs).
// Verbose/file logging itself follows Grayjay's own settings (~/.local/share/Grayjay/log.txt).
using PocLogLevel = Grayjay.Desktop.POC.LogLevel;
using PocLogger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.Cli.Host;

public static class GrayjayLogging
{
    private static readonly object Gate = new();
    private static bool _initialized;

    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized)
                return;

            // Reads ~/.local/share/Grayjay/settings.json (creates defaults) and points the
            // logger at ~/.local/share/Grayjay/log.txt.
            PocLogger.LoadFromSettings();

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

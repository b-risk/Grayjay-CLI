using System.Text.Json;
using System.Text.Json.Nodes;
using Grayjay.ClientServer.Constants;

namespace Grayjay.Cli;

internal sealed record DaemonInfo(string Url, string? Token, int Pid);

/// <summary>
/// Records the address/token of a running <c>serve</c> daemon so later one-shot commands can
/// attach to it instead of booting the engine again (<c>--attach</c>).
/// Stored next to Grayjay's own data (upstream <see cref="Directories.Base"/>), under a name
/// that does not collide with the desktop app's own port file.
/// </summary>
internal static class DaemonRegistry
{
    private const string FileName = "cli-daemon.json";

    public static string FilePath => Path.Combine(Directories.Base, FileName);

    public static void Save(Grayjay.Cli.Host.GrayjayHost host)
    {
        var info = new DaemonInfo(host.BaseUrl, host.Token, Environment.ProcessId);
        try
        {
            Directory.CreateDirectory(Directories.Base);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("warning: could not write daemon registry: " + ex.Message);
        }
    }

    public static DaemonInfo? TryLoad()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;

            var info = JsonSerializer.Deserialize<DaemonInfo>(File.ReadAllText(FilePath));
            if (info is null || string.IsNullOrWhiteSpace(info.Url) || info.Pid <= 0)
                return null;

            // Drop stale entries (process gone).
            try
            {
                System.Diagnostics.Process.GetProcessById(info.Pid);
            }
            catch (ArgumentException)
            {
                Clear();
                return null;
            }

            return info;
        }
        catch
        {
            return null;
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
        catch
        {
            // best effort
        }
    }
}

/// <summary>
/// Supplies the Playwright-backed <c>IWindowProvider</c> that plugin login and captcha need.
///
/// Returning null restores upstream's plain headless behaviour (those flows then fail with
/// "Running headless, login only supported in UI application mode"), which is what the
/// <c>GRAYJAY_CLI_NO_WINDOWS=1</c> escape hatch is for: unattended scripts that must never
/// open a browser window.
///
/// Constructing the provider is cheap - the browser is launched lazily, only when a login or
/// captcha window is actually requested.
/// </summary>
internal static class WindowProviderFactory
{
    private static Grayjay.Cli.Login.PlaywrightWindowProvider? _instance;

    public static Grayjay.ClientServer.IWindowProvider? TryCreate()
    {
        if (Environment.GetEnvironmentVariable("GRAYJAY_CLI_NO_WINDOWS") == "1")
            return null;

        try
        {
            return _instance ??= new Grayjay.Cli.Login.PlaywrightWindowProvider();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("warning: could not create the login window provider: " + ex.Message);
            return null;
        }
    }

    public static async ValueTask DisposeAsync()
    {
        if (_instance is null)
            return;

        var instance = _instance;
        _instance = null;
        await instance.DisposeAsync();
    }
}

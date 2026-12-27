namespace Grayjay.Cli.Host;

/// <summary>
/// secureblue preloads hardened_malloc into every process from <c>/etc/ld.so.preload</c>, and
/// Chromium cannot run under it: the browser child aborts with <c>free(): invalid size</c>
/// before it is ready, so every command fails before it produces a result. The CLI itself is
/// managed code and runs under hardened_malloc without trouble, so only the browser has to
/// step outside the allocator.
///
/// No environment variable can drop an entry that comes from <c>/etc/ld.so.preload</c>, so the
/// browser has to start inside a mount namespace where that file is masked. That is what
/// secureblue's <c>with-standard-malloc</c> does, and JustCef can run a launcher in front of
/// the native binary, so hand it that wrapper when the preload is present.
/// </summary>
public static class MallocExemption
{
    private const string PreloadPath = "/etc/ld.so.preload";
    private const string WrapperPath = "/usr/bin/with-standard-malloc";

    /// <summary>
    /// Whether the preload file puts hardened_malloc in front of this process. Kept separate
    /// from the file reads so the rule itself can be tested.
    /// </summary>
    public static bool ShouldExempt(string? preloadContents)
        => preloadContents is not null
           && preloadContents.Contains("libhardened_malloc", StringComparison.Ordinal);

    /// <summary>
    /// The launcher to start the native browser behind, or null to start it directly. Only a
    /// Linux system that preloads hardened_malloc and ships the wrapper gets one.
    /// </summary>
    public static string? BrowserLauncher()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(WrapperPath))
            return null;

        try
        {
            return ShouldExempt(File.ReadAllText(PreloadPath)) ? WrapperPath : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}

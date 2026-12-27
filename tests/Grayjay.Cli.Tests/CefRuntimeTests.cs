using Grayjay.Cli.Host;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="CefRuntime"/> start arguments. The host passes these straight to the native
/// browser process, and they mirror <c>Grayjay.Desktop.CEF/Program.cs</c>, so the cases
/// below pin what upstream relies on: the sandbox switch travels inside the arguments, the
/// alloy window style is used everywhere except Wayland, and the cache path is quoted.
/// </summary>
public class CefRuntimeTests
{
    private const string Cache = "/home/user/.local/share/Grayjay/cef_cache";

    [Fact]
    public void BuildStartArgs_UsesAlloyStyleWithoutASandboxSwitch_WhenSandboxedOnX11()
        => Assert.Equal(
            $"--use-alloy-style --root-cache-path=\"{Cache}\" ",
            CefRuntime.BuildStartArgs(Cache, useSandbox: true, isWayland: false, isWindowsOrMacOS: false));

    [Fact]
    public void BuildStartArgs_CarriesNoSandboxInTheArguments_WhenTheSandboxIsOff()
        => Assert.Equal(
            $"--use-alloy-style --no-sandbox --root-cache-path=\"{Cache}\" ",
            CefRuntime.BuildStartArgs(Cache, useSandbox: false, isWayland: false, isWindowsOrMacOS: false));

    [Fact]
    public void BuildStartArgs_LeavesOutAlloyStyle_OnWayland()
    {
        // Upstream leaves the window style at its default on Wayland, and the rest of the
        // arguments keep the same shape as the other platforms.
        Assert.Equal(
            $"--root-cache-path=\"{Cache}\" ",
            CefRuntime.BuildStartArgs(Cache, useSandbox: true, isWayland: true, isWindowsOrMacOS: false));

        Assert.Equal(
            $"--no-sandbox --root-cache-path=\"{Cache}\" ",
            CefRuntime.BuildStartArgs(Cache, useSandbox: false, isWayland: true, isWindowsOrMacOS: false));
    }

    [Fact]
    public void BuildStartArgs_NeverCarriesASandboxSwitch_OnWindowsOrMacOS()
    {
        foreach (bool useSandbox in new[] { true, false })
        {
            Assert.Equal(
                $"--use-alloy-style --root-cache-path=\"{Cache}\" ",
                CefRuntime.BuildStartArgs(Cache, useSandbox, isWayland: false, isWindowsOrMacOS: true));

            Assert.Equal(
                $"--use-alloy-style --root-cache-path=\"{Cache}\" ",
                CefRuntime.BuildStartArgs(Cache, useSandbox, isWayland: true, isWindowsOrMacOS: true));
        }
    }

    [Fact]
    public void BuildStartArgs_QuotesTheCachePath_SoSpacesSurvive()
    {
        const string pathWithSpace = "/home/some user/Grayjay/cef_cache";

        Assert.Contains(
            $"--root-cache-path=\"{pathWithSpace}\"",
            CefRuntime.BuildStartArgs(pathWithSpace, useSandbox: true, isWayland: false, isWindowsOrMacOS: false));
    }

    [Fact]
    public void BuildStartArgs_ReadsWaylandFromTheEnvironment()
    {
        string? original = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        try
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", null);
            Assert.StartsWith("--use-alloy-style ", CefRuntime.BuildStartArgs(Cache, useSandbox: true));

            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "wayland-0");
            Assert.Equal(
                $"--root-cache-path=\"{Cache}\" ",
                CefRuntime.BuildStartArgs(Cache, useSandbox: true));
        }
        finally
        {
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", original);
        }
    }

    [Fact]
    public void NativeExecutablePath_PointsAtTheRuntimeNextToTheApplication()
    {
        string expected = Path.Combine(
            AppContext.BaseDirectory,
            "cef",
            OperatingSystem.IsWindows() ? "justcefnative.exe" : "justcefnative");

        Assert.Equal(expected, CefRuntime.NativeExecutablePath);
    }
}

using Grayjay.Cli.Login;
using Grayjay.ClientServer;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="WindowProviderFactory"/> — decides whether this process can offer the
/// Playwright-backed <see cref="IWindowProvider"/> that plugin login and captcha need, and
/// owns its lifetime so a browser never outlives a command.
/// </summary>
public class WindowProviderFactoryTests : IAsyncLifetime
{
    private readonly string? _originalNoWindows;

    public WindowProviderFactoryTests()
    {
        _originalNoWindows = Environment.GetEnvironmentVariable("GRAYJAY_CLI_NO_WINDOWS");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("GRAYJAY_CLI_NO_WINDOWS", _originalNoWindows);
        await WindowProviderFactory.DisposeAsync();
    }

    [Fact]
    public async Task TryCreate_ReturnsThePlaywrightProvider_AndCachesIt()
    {
        Environment.SetEnvironmentVariable("GRAYJAY_CLI_NO_WINDOWS", null);

        var provider = WindowProviderFactory.TryCreate();

        Assert.NotNull(provider);
        Assert.IsType<PlaywrightWindowProvider>(provider);
        Assert.Same(provider, WindowProviderFactory.TryCreate());   // one browser per process

        await WindowProviderFactory.DisposeAsync();
    }

    [Fact]
    public void TryCreate_ReturnsNull_WhenWindowsAreDisabled()
    {
        Environment.SetEnvironmentVariable("GRAYJAY_CLI_NO_WINDOWS", "1");

        Assert.Null(WindowProviderFactory.TryCreate());
    }

    [Fact]
    public async Task TryCreate_AfterDispose_CreatesAFreshProvider()
    {
        Environment.SetEnvironmentVariable("GRAYJAY_CLI_NO_WINDOWS", null);

        var first = WindowProviderFactory.TryCreate();
        await WindowProviderFactory.DisposeAsync();
        var second = WindowProviderFactory.TryCreate();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task DisposeAsync_WithoutAnInstance_IsANoOp()
    {
        Environment.SetEnvironmentVariable("GRAYJAY_CLI_NO_WINDOWS", "1");

        await WindowProviderFactory.DisposeAsync();
        await WindowProviderFactory.DisposeAsync();

        Assert.Null(WindowProviderFactory.TryCreate());
    }
}

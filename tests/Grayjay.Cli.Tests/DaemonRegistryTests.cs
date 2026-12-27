using System.Text.Json;
using Grayjay.ClientServer.Constants;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="DaemonRegistry"/> — the discovery file that lets one-shot commands attach to a
/// running <c>serve</c> daemon. These tests keep the user's real registry entry safe by
/// backing it up and restoring it.
/// </summary>
public class DaemonRegistryTests : IDisposable
{
    private readonly string _path = DaemonRegistry.FilePath;
    private readonly string? _backup;

    public DaemonRegistryTests()
    {
        _backup = File.Exists(_path) ? File.ReadAllText(_path) : null;
        DaemonRegistry.Clear();
    }

    public void Dispose()
    {
        if (_backup is null)
        {
            DaemonRegistry.Clear();
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, _backup);
        }
    }

    private void Write(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, json);
    }

    [Fact]
    public void FilePath_SitsNextToTheDesktopAppData()
    {
        Assert.Equal(Path.Combine(Directories.Base, "cli-daemon.json"), DaemonRegistry.FilePath);
        Assert.EndsWith("cli-daemon.json", DaemonRegistry.FilePath);
    }

    [Fact]
    public void TryLoad_WithNoFile_ReturnsNull()
    {
        Assert.False(File.Exists(_path));
        Assert.Null(DaemonRegistry.TryLoad());
    }

    [Fact]
    public void Clear_WithNoFile_IsANoOp()
    {
        DaemonRegistry.Clear();

        Assert.Null(DaemonRegistry.TryLoad());
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("null")]
    [InlineData("""{"Url":"http://127.0.0.1:1"}""")]                 // no Pid => defaults to 0
    [InlineData("""{"Url":"http://127.0.0.1:1","Pid":0}""")]         // pid 0 never exists
    public void TryLoad_WithUnusableContent_ReturnsNull(string json)
    {
        Write(json);

        Assert.Null(DaemonRegistry.TryLoad());
    }

    [Fact]
    public void TryLoad_WithEmptyUrl_ReturnsNull()
    {
        Write($$"""{"Url":"","Token":"t","Pid":{{Environment.ProcessId}}}""");

        Assert.Null(DaemonRegistry.TryLoad());
    }

    [Fact]
    public void TryLoad_WithALiveProcess_ReturnsTheEntry()
    {
        Write($$"""{"Url":"http://127.0.0.1:12345","Token":"tok","Pid":{{Environment.ProcessId}}}""");

        var info = DaemonRegistry.TryLoad();

        Assert.NotNull(info);
        Assert.Equal("http://127.0.0.1:12345", info!.Url);
        Assert.Equal("tok", info.Token);
        Assert.Equal(Environment.ProcessId, info.Pid);
    }

    [Fact]
    public void TryLoad_WithADeadProcess_DropsTheStaleEntry()
    {
        // A pid that cannot exist: Process.GetProcessById throws, so the entry is dropped.
        Write($$"""{"Url":"http://127.0.0.1:12345","Token":"tok","Pid":{{int.MaxValue - 1}}}""");

        Assert.Null(DaemonRegistry.TryLoad());
        Assert.False(File.Exists(_path), "a stale registry entry must be removed");
    }

    [Fact]
    public void Clear_RemovesAnExistingEntry()
    {
        Write($$"""{"Url":"http://127.0.0.1:12345","Token":"tok","Pid":{{Environment.ProcessId}}}""");
        Assert.True(File.Exists(_path));

        DaemonRegistry.Clear();

        Assert.False(File.Exists(_path));
        Assert.Null(DaemonRegistry.TryLoad());
    }

    [Fact]
    public void DaemonInfo_RoundTripsThroughJson()
    {
        var info = new DaemonInfo("http://127.0.0.1:1", "token", 4711);

        var json = JsonSerializer.Serialize(info);
        var back = JsonSerializer.Deserialize<DaemonInfo>(json);

        Assert.Equal(info, back);
    }
}

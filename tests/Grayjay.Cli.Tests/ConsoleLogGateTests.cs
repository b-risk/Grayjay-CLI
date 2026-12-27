using Grayjay.Cli.Host;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// The gate that keeps upstream's console logging to the level a run asked for. It exists because
/// upstream writes to the console without passing the configured level: its bootstrap logger, which
/// owns the console until the settings are read, always writes at Verbose and reports its own
/// cancellation when it is replaced.
/// </summary>
public class ConsoleLogGateTests
{
    private const int Warning = 2;

    private static (ConsoleLogGate Gate, StringWriter Target) NewGate(bool verbose = false, int level = Warning)
    {
        var target = new StringWriter();
        return (new ConsoleLogGate(target, verbose, level), target);
    }

    private static string[] Lines(StringWriter target) =>
        target.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void DropsInfoEntriesAtTheDefaultLevel()
    {
        // These two are what a plain release run showed before the gate: they are written while
        // GrayjaySettings is first read, by the bootstrap logger, at Verbose.
        var (gate, target) = NewGate();

        gate.Write("[2026-10-15 19:20:06.413] [INFO] [ManagedThreadPool] New threadpool created (16)\n");
        gate.Write("[2026-10-15 19:20:06.438] [INFO] [ManagedThreadPool] New threadpool created (4)\n");

        Assert.Empty(Lines(target));
    }

    [Fact]
    public void KeepsWarningsAndErrors()
    {
        var (gate, target) = NewGate();

        gate.Write("[2026-10-15 19:20:07.122] [WARNING] [StatePlatform] StatePlatform Initialize\n");
        gate.Write("[2026-10-15 19:20:07.440] [ERROR] [StatePlugins] Failed to check updates for plugin [GrayjayExample]\n");

        string[] lines = Lines(target);
        Assert.Equal(2, lines.Length);
        Assert.Contains("[WARNING]", lines[0]);
        Assert.Contains("[ERROR]", lines[1]);
    }

    [Fact]
    public void KeepsEverythingUnderVerbose()
    {
        var (gate, target) = NewGate(verbose: true);

        gate.Write("[2026-10-15 19:20:06.413] [INFO] [ManagedThreadPool] New threadpool created (16)\n");
        gate.Write("[2026-10-15 19:20:06.500] [DEBUG] [StateApp] Startup detail\n");

        Assert.Equal(2, Lines(target).Length);
    }

    [Fact]
    public void LowersToErrorsOnlyWhenTheSettingSaysSo()
    {
        var (gate, target) = NewGate();
        gate.SetLevel(1);

        gate.Write("[2026-10-15 19:20:07.122] [WARNING] [StatePlatform] StatePlatform Initialize\n");
        gate.Write("[2026-10-15 19:20:07.440] [ERROR] [StatePlugins] Failed to check updates\n");

        string[] lines = Lines(target);
        Assert.Single(lines);
        Assert.Contains("[ERROR]", lines[0]);
    }

    [Fact]
    public void DropsTheBootstrapLoggerCancellationAndItsStackTrace()
    {
        // Upstream disposes its bootstrap logger once the settings are read, and that logger's
        // flush loop reports the resulting cancellation with a bare Console.WriteLine carrying the
        // whole exception. Its frames follow on lines of their own.
        var (gate, target) = NewGate();

        gate.Write("Log flusher exited with exception: System.Threading.Tasks.TaskCanceledException: A task was canceled.\n");
        gate.Write("   at Grayjay.Desktop.POC.Log.<.ctor>b__7_0()\n");
        gate.Write("   at System.Threading.Tasks.Task.<>c.<.cctor>b__281_0(Object state)\n");
        gate.Write("[2026-10-15 19:20:07.122] [WARNING] [StatePlatform] StatePlatform Initialize\n");

        string[] lines = Lines(target);
        Assert.Single(lines);
        Assert.Contains("StatePlatform", lines[0]);
    }

    [Fact]
    public void KeepsTheContinuationOfAnEntryThatWasKept()
    {
        // An entry's exception is appended to the same console message, so its continuation lines
        // carry no level but belong to an entry that was printed.
        var (gate, target) = NewGate();

        gate.Write("[2026-10-15 19:20:07.440] [ERROR] [StatePlugins] Failed to check updates for plugin [GrayjayExample]\n");
        gate.Write("Exception: Connection refused [::ffff:127.0.0.1]:8891 (127.0.0.1:8891)\n");
        gate.Write("Stack Trace:    at System.Net.HttpWebRequest.GetResponse()\n");

        Assert.Equal(3, Lines(target).Length);
    }

    [Fact]
    public void KeepsOutputThatDidNotComeFromTheLoggers()
    {
        // Upstream prints the odd line without a level of its own, such as this one from
        // Logger.LoadFromSettings. Nothing about it says which level it was meant for, so the gate
        // is not the thing to hide it.
        var (gate, target) = NewGate();

        gate.Write("Failed to update Logger:\nSome reason\n");

        Assert.Equal(2, Lines(target).Length);
    }

    [Fact]
    public void AssemblesLinesFromSeparateWrites()
    {
        // Console.WriteLine sends the text and then the newline as two writes.
        var (gate, target) = NewGate();

        gate.Write("[2026-10-15 19:20:07.440] [ERROR] [StatePlugins] Failed to check updates");
        Assert.Empty(Lines(target));

        gate.Write("\n");
        Assert.Single(Lines(target));
    }

    [Fact]
    public void EmitsAnUnterminatedLineOnFlush()
    {
        var (gate, target) = NewGate();

        gate.Write("[2026-10-15 19:20:07.122] [WARNING] [StatePlatform] StatePlatform Initialize");
        Assert.Empty(Lines(target));

        gate.Flush();

        Assert.Single(Lines(target));
    }

    [Fact]
    public void NormalisesWindowsLineEndings()
    {
        var (gate, target) = NewGate();

        gate.Write("[2026-10-15 19:20:07.122] [WARNING] [StatePlatform] StatePlatform Initialize\r\n");

        string written = target.ToString();
        Assert.Equal("[2026-10-15 19:20:07.122] [WARNING] [StatePlatform] StatePlatform Initialize" + Environment.NewLine, written);
        Assert.DoesNotContain('\r', written);
    }
}

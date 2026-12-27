using System.Text;

namespace Grayjay.Cli.Host;

/// <summary>
/// Filters what upstream writes to <see cref="Console.Out"/> before it reaches the terminal.
///
/// Upstream's logger writes every entry straight to the console, and the level in the shared
/// Grayjay settings is what normally keeps that quiet. Two things reach the terminal anyway, both
/// from the throwaway logger upstream installs before the settings are read (see
/// <c>Grayjay.ClientServer/Logger.cs</c>, the static logger field):
///
/// * its own entries, which it always writes at Verbose no matter what the settings say, and
/// * the cancellation it reports when the settings-driven logger replaces it.
///
/// Reading the settings is both what replaces that logger and what makes it log, so this gate has
/// to be in place before the first settings access - which is why <see cref="GrayjayLogging"/>
/// installs it first and corrects the level afterwards. Entries carrying a level are forwarded
/// when they are at or above the level the run asked for; every other line is passed through, so
/// output that is not upstream's logging is never swallowed. <c>--verbose</c> forwards everything.
/// </summary>
public sealed class ConsoleLogGate : TextWriter
{
    /// <summary>Level names as upstream formats them, against the values of its LogLevel enum.</summary>
    private static readonly Dictionary<string, int> LevelNames = new()
    {
        ["ERROR"] = 1,
        ["WARNING"] = 2,
        ["INFO"] = 3,
        ["VERBOSE"] = 4,
        ["DEBUG"] = 5
    };

    private const string BootstrapCancellation = "Log flusher exited with exception:";

    private readonly TextWriter _target;
    private readonly bool _verbose;
    private readonly object _lock = new();
    private readonly StringBuilder _pending = new();

    private int _level;
    private bool _inBootstrapStack;

    /// <param name="target">Where forwarded lines go. Normally the terminal's error stream.</param>
    /// <param name="verbose">Forward every line, whatever its level.</param>
    /// <param name="level">The lowest level to forward, as an upstream LogLevel value.</param>
    public ConsoleLogGate(TextWriter target, bool verbose, int level)
    {
        _target = target;
        _verbose = verbose;
        _level = level;
    }

    /// <summary>
    /// Takes over <see cref="Console.Out"/> and hands back the gate, so the caller can correct the
    /// level once the settings it depends on have been read.
    /// </summary>
    public static ConsoleLogGate Install(bool verbose, int level)
    {
        var gate = new ConsoleLogGate(Console.Out, verbose, level);
        Console.SetOut(gate);
        return gate;
    }

    /// <summary>Sets the lowest level to forward.</summary>
    public void SetLevel(int level) => _level = level;

    public override Encoding Encoding => _target.Encoding;

    public override void Write(char value)
    {
        lock (_lock)
        {
            // Console.WriteLine sends the text and then the newline as separate writes, so lines
            // are assembled here and judged whole.
            if (value == '\n')
            {
                EmitLocked();
                _pending.Clear();
            }
            else if (value != '\r')
                _pending.Append(value);
        }
    }

    public override void Write(string? value)
    {
        if (value == null)
            return;

        lock (_lock)
        {
            foreach (char c in value)
            {
                if (c == '\n')
                {
                    EmitLocked();
                    _pending.Clear();
                }
                else if (c != '\r')
                    _pending.Append(c);
            }
        }
    }

    public override void Flush()
    {
        lock (_lock)
        {
            // A line that was never terminated still has to reach the terminal.
            if (_pending.Length > 0)
            {
                EmitLocked();
                _pending.Clear();
            }

            _target.Flush();
        }
    }

    protected override void Dispose(bool disposing)
    {
        // The terminal is not this gate's to close.
    }

    private void EmitLocked()
    {
        string line = _pending.ToString();
        if (ShouldForward(line))
            _target.WriteLine(line);
    }

    private bool ShouldForward(string line)
    {
        if (_verbose)
            return true;

        // Upstream's replaced bootstrap logger reports its own cancellation with a bare
        // Console.WriteLine carrying the whole exception, so the frames after that line have no
        // level to judge them by.
        if (_inBootstrapStack)
        {
            if (IsStackTraceLine(line))
                return false;

            _inBootstrapStack = false;
        }

        if (line.StartsWith(BootstrapCancellation, StringComparison.Ordinal))
        {
            _inBootstrapStack = true;
            return false;
        }

        // Nothing that lacks a level was written by upstream's logger, so it is not this gate's
        // to drop.
        int level = LevelOf(line);
        return level < 0 || level <= _level;
    }

    private static bool IsStackTraceLine(string line) =>
        line.StartsWith("   at ", StringComparison.Ordinal)
        || line.StartsWith("Exception: ", StringComparison.Ordinal)
        || line.StartsWith("Stack Trace:", StringComparison.Ordinal);

    /// <summary>
    /// Reads the level out of upstream's entry format, <c>[timestamp] [LEVEL] [tag] message</c>.
    /// Returns -1 for anything that is not one of its entries.
    /// </summary>
    private static int LevelOf(string line)
    {
        // The timestamp occupies the first bracket pair, so the level is the second one.
        if (!line.StartsWith('['))
            return -1;

        int levelStart = line.IndexOf("] [", 2, StringComparison.Ordinal);
        if (levelStart < 0)
            return -1;

        levelStart += 3;
        int levelEnd = line.IndexOf("] ", levelStart, StringComparison.Ordinal);
        if (levelEnd < 0)
            return -1;

        return LevelNames.TryGetValue(line[levelStart..levelEnd], out int level) ? level : -1;
    }
}

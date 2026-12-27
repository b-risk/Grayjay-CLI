namespace Grayjay.Cli;

/// <summary>Very small argv parser: <c>--flag</c> or <c>--key value</c> plus positionals.</summary>
internal sealed class ParsedOptions
{
    public List<string> Positional { get; } = new();
    public Dictionary<string, string?> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Has(string name) => Flags.ContainsKey(name);

    public bool Bool(string name) => Flags.TryGetValue(name, out var v) && (v is null || v is "true" or "1");

    public string? Value(string name) => Flags.TryGetValue(name, out var v) ? v : null;

    public static ParsedOptions Parse(string[] args)
    {
        var result = new ParsedOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg == "--")
            {
                for (var j = i + 1; j < args.Length; j++)
                    result.Positional.Add(args[j]);
                break;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var name = arg[2..];
                if (name.Length == 0)
                    continue;

                // --key=value
                var eq = name.IndexOf('=');
                if (eq >= 0)
                {
                    result.Flags[name[..eq]] = name[(eq + 1)..];
                    continue;
                }

                // --key value, but only for options that actually take a value. A boolean flag
                // must never swallow the next token, or `--attach plugins list` would parse
                // "plugins" as the value of --attach and silently run a different command.
                if (ValueOptions.Contains(name) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    result.Flags[name] = args[i + 1];
                    i++;
                }
                else
                {
                    result.Flags[name] = null;
                }

                continue;
            }

            result.Positional.Add(arg);
        }

        return result;
    }

    /// <summary>Options that consume the following token; everything else is a boolean flag.</summary>
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "window-id", "base-url", "token", "body", "type", "page-size", "id", "url", "wait",
        "video", "audio", "subtitle", "manifest"
    };
}

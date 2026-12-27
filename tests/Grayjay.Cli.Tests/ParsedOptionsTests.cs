using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="ParsedOptions.Parse"/> / <c>Has</c> / <c>Bool</c> / <c>Value</c>.
/// The rule that matters: only options listed in <c>ValueOptions</c> consume the following
/// token, so <c>--attach plugins list</c> is not parsed as <c>--attach</c>="plugins".
/// </summary>
public class ParsedOptionsTests
{
    [Fact]
    public void BooleanFlag_BeforeSubcommand_DoesNotSwallowTheNextToken()
    {
        var opt = ParsedOptions.Parse(new[] { "--attach", "plugins", "list" });

        Assert.True(opt.Has("attach"));
        Assert.True(opt.Bool("attach"));       // bare flag => true
        Assert.Null(opt.Value("attach"));      // ...but it has no value
        Assert.Equal(new[] { "plugins", "list" }, opt.Positional);
    }

    [Fact]
    public void BooleanFlag_AfterSubcommand_DoesNotSwallowTheFollowingToken()
    {
        var opt = ParsedOptions.Parse(new[] { "plugins", "list", "--attach" });

        Assert.True(opt.Bool("attach"));
        Assert.Equal(new[] { "plugins", "list" }, opt.Positional);
    }

    [Fact]
    public void Verbose_IsABooleanFlag_AndDefaultsOff()
    {
        var on = ParsedOptions.Parse(new[] { "--verbose", "plugins", "list" });

        Assert.True(on.Bool("verbose"));
        Assert.Equal(new[] { "plugins", "list" }, on.Positional);

        var off = ParsedOptions.Parse(new[] { "plugins", "list" });

        Assert.False(off.Bool("verbose"));
    }

    [Fact]
    public void NoToken_IsABooleanFlag_AndDefaultsOff()
    {
        // The flag a player-needs-no-header workflow turns on: it must not swallow `serve`.
        var on = ParsedOptions.Parse(new[] { "serve", "--no-token" });

        Assert.True(on.Bool("no-token"));
        Assert.Equal(new[] { "serve" }, on.Positional);

        var off = ParsedOptions.Parse(new[] { "serve" });

        Assert.False(off.Bool("no-token"));
    }

    [Fact]
    public void ValueOption_ConsumesTheNextToken_AndKeepsPositionalOrder()
    {
        var opt = ParsedOptions.Parse(new[] { "--wait", "5000", "search", "hello world" });

        Assert.Equal("5000", opt.Value("wait"));
        Assert.Equal(new[] { "search", "hello world" }, opt.Positional);
    }

    [Fact]
    public void ValueOption_EqualsForm_IsAccepted()
    {
        var opt = ParsedOptions.Parse(new[] { "--base-url=http://127.0.0.1:9999", "version" });

        Assert.Equal("http://127.0.0.1:9999", opt.Value("base-url"));
        Assert.Equal(new[] { "version" }, opt.Positional);
    }

    [Fact]
    public void ValueOption_AtEndWithoutValue_BecomesAnEmptyFlag()
    {
        var opt = ParsedOptions.Parse(new[] { "search", "x", "--wait" });

        Assert.True(opt.Has("wait"));
        Assert.Null(opt.Value("wait"));
        Assert.Equal(new[] { "search", "x" }, opt.Positional);
    }

    [Fact]
    public void ValueOption_DoesNotConsumeAnotherOption()
    {
        var opt = ParsedOptions.Parse(new[] { "--body", "--json", "api", "POST", "X" });

        Assert.Null(opt.Value("body"));
        Assert.True(opt.Bool("json"));
        Assert.Equal(new[] { "api", "POST", "X" }, opt.Positional);
    }

    [Fact]
    public void DoubleDash_StopsOptionParsing()
    {
        var opt = ParsedOptions.Parse(new[] { "search", "--", "--not-an-option", "-x" });

        Assert.Equal(new[] { "search", "--not-an-option", "-x" }, opt.Positional);
        Assert.False(opt.Has("not-an-option"));
        Assert.False(opt.Has("-x"));
    }

    [Fact]
    public void OptionNames_AreCaseInsensitive()
    {
        var opt = ParsedOptions.Parse(new[] { "--ATTACH" });

        Assert.True(opt.Has("attach"));
        Assert.True(opt.Has("AtTaCh"));
        Assert.True(opt.Bool("attach"));
    }

    [Theory]
    [InlineData(null, true)]        // --json           (bare flag)
    [InlineData("1", true)]         // --json=1
    [InlineData("true", true)]      // --json=true
    [InlineData("false", false)]    // --json=false
    [InlineData("plugins", false)]  // --json=plugins
    [InlineData("", false)]         // --json=
    public void Bool_InterpretsFlagValues(string? value, bool expected)
    {
        var opt = value is null
            ? ParsedOptions.Parse(new[] { "--json" })
            : ParsedOptions.Parse(new[] { $"--json={value}" });

        Assert.True(opt.Has("json"));
        Assert.Equal(expected, opt.Bool("json"));
    }

    [Fact]
    public void Bool_And_Has_AreFalseForMissingOptions()
    {
        var opt = ParsedOptions.Parse(new[] { "version" });

        Assert.False(opt.Has("json"));
        Assert.False(opt.Bool("json"));
        Assert.Null(opt.Value("json"));
    }

    [Fact]
    public void SingleDashTokens_ArePositional()
    {
        var opt = ParsedOptions.Parse(new[] { "-h" });

        Assert.Equal(new[] { "-h" }, opt.Positional);
        Assert.False(opt.Has("h"));
    }

    [Fact]
    public void EmptyInput_YieldsNothing()
    {
        var opt = ParsedOptions.Parse(Array.Empty<string>());

        Assert.Empty(opt.Positional);
        Assert.Empty(opt.Flags);
    }
}

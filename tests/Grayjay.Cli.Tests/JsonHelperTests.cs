using System.Text.Json.Nodes;
using Grayjay.Cli.Client;
using Xunit;

namespace Grayjay.Cli.Tests;

/// <summary>
/// <see cref="Json"/> — the case-insensitive readers the CLI uses instead of binding to
/// Grayjay's DTOs.
/// </summary>
public class JsonHelperTests
{
    private static JsonNode Parse(string json) => JsonNode.Parse(json)!;

    [Fact]
    public void Prop_IsCaseInsensitive()
    {
        var node = Parse("""{"PagerID":"abc","Results":[]}""");

        Assert.Equal("abc", node.Prop("pagerID")!.GetValue<string>());
        Assert.Equal("abc", node.Prop("PAGERID")!.GetValue<string>());
        Assert.NotNull(node.Prop("results"));
    }

    [Fact]
    public void Prop_ReturnsNull_ForMissingPropertyOrNonObject()
    {
        var node = Parse("""{"a":1}""");

        Assert.Null(node.Prop("missing"));
        Assert.Null(node.Prop("a")!.Prop("deeper"));            // value is not an object
        Assert.Null(Parse("[1,2]").Prop("anything"));           // array has no properties
        Assert.Null(((JsonNode?)null).Prop("anything"));        // null node
    }

    [Fact]
    public void Prop_ReturnsNull_ForJsonNull()
    {
        var node = Parse("""{"a":null}""");

        Assert.Null(node.Prop("a"));
    }

    [Fact]
    public void Str_ReadsStringsNumbersAndBooleansAsText()
    {
        var node = Parse("""{"s":"value","n":42,"b":true,"o":{"x":1},"nil":null}""");

        Assert.Equal("value", node.Str("s"));
        Assert.Equal("42", node.Str("n"));
        Assert.Equal("true", node.Str("b"));
        Assert.Equal("""{"x":1}""", node.Str("o"));   // falls back to raw JSON
        Assert.Null(node.Str("nil"));
        Assert.Null(node.Str("missing"));
        Assert.Null(((JsonNode?)null).Str("s"));
    }

    [Fact]
    public void Num_ReadsNumbers_AndNullOtherwise()
    {
        var node = Parse("""{"n":42,"f":1.5,"s":"42","b":true}""");

        Assert.Equal(42L, node.Num("n"));
        Assert.Null(node.Num("f"));      // long only
        Assert.Null(node.Num("s"));
        Assert.Null(node.Num("b"));
        Assert.Null(node.Num("missing"));
    }

    [Fact]
    public void Bool_ReadsBooleans_AndNullOtherwise()
    {
        var node = Parse("""{"t":true,"f":false,"s":"true","n":1}""");

        Assert.True(node.Bool("t"));
        Assert.False(node.Bool("f"));
        Assert.Null(node.Bool("s"));
        Assert.Null(node.Bool("n"));
        Assert.Null(node.Bool("missing"));
    }

    [Fact]
    public void Items_DefaultIsTheResultsArray()
    {
        var node = Parse("""{"Results":[{"a":1},{"a":2}]}""");

        Assert.Equal(2, node.Items().Count);
    }

    [Fact]
    public void Items_ToleratesABareArrayPayload()
    {
        var node = Parse("""[1,2,3]""");

        Assert.Equal(3, node.Items().Count);
    }

    [Fact]
    public void Items_IsEmpty_WhenMissingOrNotAnArray()
    {
        Assert.Empty(Parse("""{"Other":[]}""").Items());
        Assert.Empty(Parse("""{"Results":null}""").Items());
        Assert.Empty(Parse("""{"Results":{"a":1}}""").Items());
        Assert.Empty(((JsonNode?)null).Items());
    }

    [Fact]
    public void Items_CanNameTheArray()
    {
        var node = Parse("""{"Results":[1],"Downloads":[1,2]}""");

        Assert.Single(node.Items("Results"));
        Assert.Equal(2, node.Items("Downloads").Count);
    }

    [Fact]
    public void HasMore_ReadsEitherCasing_AndDefaultsToFalse()
    {
        Assert.True(Parse("""{"HasMore":true}""").HasMore());
        Assert.True(Parse("""{"hasMore":true}""").HasMore());
        Assert.False(Parse("""{"HasMore":false}""").HasMore());
        Assert.False(Parse("""{}""").HasMore());
        Assert.False(((JsonNode?)null).HasMore());
    }
}

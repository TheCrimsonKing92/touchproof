using Mcg.AgentOrchestrator.Core;

public sealed class OneLineTextTests
{
    [Fact]
    public void Defaults_flatten_control_characters_and_keep_quotes()
    {
        const string input = "a\rb\nc\r\nd\te\u0085f\"";
        const string expected = "a b c d e f\"";
        Assert.Equal(expected, OneLineText.Flatten(input));
        Assert.Equal(expected, OneLineText.Flatten(input, new()));
    }

    [Fact]
    public void Options_preserve_control_characters_and_replace_quotes()
    {
        Assert.Equal("a  b\tc\u0085d'", OneLineText.Flatten("a\r\nb\tc\u0085d\"",
            new(CollapseCrLf: false, ReplaceTab: false, ReplaceNel: false, QuoteReplacement: '\'')));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(2, "a ")]
    [InlineData(3, "a b")]
    [InlineData(4, "a b")]
    public void Bounds_the_normalized_text(int cap, string expected)
    {
        Assert.Equal(expected, OneLineText.Flatten("a\r\nb",
            new(CollapseCrLf: true, MaxLength: cap)));
    }
}

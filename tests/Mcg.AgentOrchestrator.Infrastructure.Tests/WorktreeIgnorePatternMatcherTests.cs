using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: pure matcher calls with local inputs.
public sealed class WorktreeIgnorePatternMatcherTests
{
    [Theory]
    [InlineData("[ab]", "a", "c", false)]
    [InlineData("[a-cx-z]", "y", "d", false)]
    [InlineData("[0-9]", "5", "a", false)]
    [InlineData("[a-a]", "a", "b", false)]
    [InlineData("[!a-c]", "d", "/", false)]
    [InlineData("[^0-9]", "a", "/", false)]
    [InlineData("[!]a]", "b", "]", false)]
    [InlineData("[]a-c]", "]", "d", false)]
    [InlineData(@"[a\]]", "]", "b", false)]
    [InlineData("[[]", "[", "]", false)]
    [InlineData("[-a]", "-", "b", false)]
    [InlineData("[a-]", "-", "b", false)]
    [InlineData("[a-c-]", "-", "d", false)]
    [InlineData("[A-C]", "B", "b", false)]
    [InlineData("[A-C].TMP", "b.tmp", "D.tmp", true)]
    [InlineData("[a-c].tmp", "B.TMP", "D.TMP", true)]
    [InlineData(@"\#hash", "#hash", "hash", false)]
    [InlineData(@"\!bang", "!bang", "bang", false)]
    [InlineData(@"a\ b", "a b", "ab", false)]
    [InlineData("space\\ ", "space ", "space", false)]
    [InlineData(@"\[x\]", "[x]", "x", false)]
    [InlineData(@"\*star*", "*star-more", "star-more", false)]
    [InlineData(@"mark\?", "mark?", "markx", false)]
    [InlineData(@"a\\b", @"a\b", "ab", false)]
    [InlineData("[!a]?b", "éb", "ébz", false)]
    [InlineData("[!a]b", "cb", "éb", false)]
    [InlineData("logs/**/[ab]?.tmp", "logs/a1.tmp", "logs/sub/c1.tmp", false)]
    [InlineData("logs/**/[ab]?.tmp", "logs/sub/a1.tmp", "logs/sub/a12.tmp", false)]
    public void IsMatch_SupportedPattern_UsesGitByteAndCaseRules(
        string line, string matched, string unmatched, bool ignoreCase)
    {
        Assert.True(WorktreeIgnorePatternMatcher.TryCompile(line, ignoreCase, out var matcher, out var reason), reason);
        Assert.NotNull(matcher);
        Assert.True(matcher.IsMatch(matched));
        Assert.False(matcher.IsMatch(unmatched));
    }

    [Theory]
    [InlineData("[]", "unterminated character class", false)]
    [InlineData("[!]", "unterminated character class", false)]
    [InlineData(@"file\", "trailing backslash", false)]
    [InlineData(@"dir\/file", "escaped slash", false)]
    [InlineData(@"\A", "escaped letter or digit", true)]
    [InlineData("[[:alpha:]]", "named character class or POSIX bracket construct", false)]
    [InlineData("[[.a.]]", "named character class or POSIX bracket construct", false)]
    [InlineData("[[=a=]]", "named character class or POSIX bracket construct", false)]
    [InlineData("[é]", "non-ASCII character in character class", false)]
    [InlineData("[a-é]", "non-ASCII character in character class range", false)]
    [InlineData("é", "non-ASCII character", false)]
    [InlineData("[z-a]", "descending range", false)]
    [InlineData(@"[a-\z]", "escape inside character class range", false)]
    [InlineData(@"[a\]-z]", "escape inside character class range", false)]
    [InlineData(@"[a\-z]", "escape inside character class", false)]
    [InlineData("[A-z]", "mixed-kind range endpoints", true)]
    [InlineData("[+-*]", "range endpoints must be ASCII letters or digits", false)]
    [InlineData("[a-/]", "range endpoints must be ASCII letters or digits", false)]
    [InlineData("[a-c-e]", "hyphen after range", false)]
    [InlineData("[--a]", "ambiguous range hyphen", false)]
    [InlineData("[/]", "slash in character class", false)]
    [InlineData("[A]", "uppercase class member under ignorecase", true)]
    public void TryCompile_UnsupportedPattern_DeclinesWithShape(string line, string problem, bool ignoreCase)
    {
        Assert.False(WorktreeIgnorePatternMatcher.TryCompile(line, ignoreCase, out var matcher, out var reason));
        Assert.Null(matcher);
        Assert.Equal("unsupported ignore pattern: " + problem, reason);
    }
}

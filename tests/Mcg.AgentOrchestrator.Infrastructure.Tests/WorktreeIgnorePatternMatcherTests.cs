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

    [Fact]
    public void TryCompile_RepeatedLine_ReusesOnlyTheSameCaseMode()
    {
        const string line = "[a-c].tmp";
        Assert.True(WorktreeIgnorePatternMatcher.TryCompile(line, false, out var sensitive, out var first), first);
        Assert.True(WorktreeIgnorePatternMatcher.TryCompile(line, false, out var repeated, out var second), second);
        Assert.True(WorktreeIgnorePatternMatcher.TryCompile(line, true, out var folded, out var third), third);
        Assert.Same(sensitive, repeated);
        Assert.NotSame(sensitive, folded);
        Assert.NotNull(sensitive);
        Assert.NotNull(folded);
        Assert.True(sensitive.IsMatch("a.tmp"));
        Assert.True(folded.IsMatch("a.tmp"));
        Assert.False(sensitive.IsMatch("B.TMP"));
        Assert.True(folded.IsMatch("B.TMP"));
        Assert.False(sensitive.IsMatch("d.tmp"));
        Assert.False(folded.IsMatch("d.tmp"));
    }

    [Fact]
    public void TryCompile_RepeatedDecline_PreservesReason()
    {
        Assert.False(WorktreeIgnorePatternMatcher.TryCompile("[z-a]", false, out var first, out var reason));
        Assert.False(WorktreeIgnorePatternMatcher.TryCompile("[z-a]", false, out var second, out var repeated));
        Assert.Null(first);
        Assert.Null(second);
        Assert.Equal("unsupported ignore pattern: descending range", reason);
        Assert.Equal(reason, repeated);
    }

    [Fact]
    public void TryCompile_FullCache_RetainsBothOutcomesAndRecompilesOverflow()
    {
        var calls = 0;
        bool Compile(string line, bool ignoreCase,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorktreeIgnorePatternMatcher? matcher,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? reason)
        {
            calls++;
            return WorktreeIgnorePatternMatcher.CompileUncached(line, ignoreCase, out matcher, out reason);
        }

        var cache = new WorktreeIgnorePatternCache(2, Compile);
        Assert.True(cache.TryCompile("*.txt", false, out var admitted, out var error), error);
        Assert.False(cache.TryCompile("[z-a]", false, out _, out var decline));
        Assert.Equal("unsupported ignore pattern: descending range", decline);
        Assert.Equal(2, cache.Count);

        foreach (var (line, match, miss) in new[] { ("*.TXT", "file.TXT", "file.txt"), ("file.tmp", "file.tmp", "file.TMP") })
        {
            Assert.True(cache.TryCompile(line, false, out var overflow, out var first), first);
            Assert.True(cache.TryCompile(line, false, out var again, out var second), second);
            Assert.NotSame(overflow, again);
            Assert.NotNull(overflow);
            Assert.NotNull(again);
            Assert.True(overflow.IsMatch(match));
            Assert.False(overflow.IsMatch(miss));
            Assert.True(again.IsMatch(match));
            Assert.False(again.IsMatch(miss));
        }
        Assert.False(cache.TryCompile("[]", false, out _, out var problem));
        Assert.Equal("unsupported ignore pattern: unterminated character class", problem);
        Assert.Equal(7, calls);
        Assert.Equal(2, cache.Count);

        Assert.True(cache.TryCompile("*.txt", false, out var retained, out var failure), failure);
        Assert.Same(admitted, retained);
        Assert.False(cache.TryCompile("[z-a]", false, out var rejected, out var reason));
        Assert.Null(rejected);
        Assert.Equal(decline, reason);
        Assert.Equal(7, calls);
    }
}

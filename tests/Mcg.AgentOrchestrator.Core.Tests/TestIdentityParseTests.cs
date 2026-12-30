using Mcg.AgentOrchestrator.Core;

// Parallel-safe: pure parsing with no shared state.
public sealed class TestIdentityParseTests
{
    [Theory]
    [InlineData("Ns.Cls.M", "Ns", "Cls", "", "M", "")]
    [InlineData("Ns.Cls.M(value: 1.5)", "Ns", "Cls", "", "M", "(value: 1.5)")]
    [InlineData("Ns.Cls.M(a: \"x.y\", b: 2)", "Ns", "Cls", "", "M", "(a: \"x.y\", b: 2)")]
    [InlineData("Ns.Cls.M[Case 1]", "Ns", "Cls", "", "M", "[Case 1]")]
    [InlineData("Ns.Cls.M<int>(value: 1)", "Ns", "Cls", "", "M", "<int>(value: 1)")]
    [InlineData("Ns.Outer+Inner.M", "Ns", "Outer", "Inner", "M", "")]
    [InlineData("Ns.Outer+Inner.M(value: 1.5)", "Ns", "Outer", "Inner", "M", "(value: 1.5)")]
    [InlineData("Cls.M", "", "Cls", "", "M", "")]
    [InlineData("Cls", "", "Cls", "", "", "")]
    [InlineData("Cls(x)", "", "Cls", "", "", "(x)")]
    [InlineData("", "", "", "", "", "")]
    [InlineData("Ns.A+B+C.M", "Ns", "A", "B+C", "M", "")]
    [InlineData("Ns.A++C.M", "Ns", "A", "+C", "M", "")]
    [InlineData("Ns.Cls.M<System.Int32>(value: 1)", "Ns", "Cls", "", "M", "<System.Int32>(value: 1)")]
    [InlineData("Ns.C<T>.M", "Ns", "C<T>", "", "M", "")]
    [InlineData("Ns.C<A+B[]>.M", "Ns", "C<A+B[]>", "", "M", "")]
    [InlineData("A.B.Cls.M[Case 1.5]", "A.B", "Cls", "", "M", "[Case 1.5]")]
    public void ParseSeparatesClassAndMethodFromSuffix(string identity, string ns, string outer,
        string nested, string method, string suffix)
    {
        var parsed = TestIdentity.Parse(identity);
        Assert.Equal(ns, parsed.Namespace);
        Assert.Equal(outer, parsed.OuterClass);
        Assert.Equal(nested.Length == 0 ? Array.Empty<string>() : nested.Split('+'), parsed.NestedClassChain);
        Assert.Equal(method, parsed.Method);
        Assert.Equal(suffix, parsed.DataCaseSuffix);
    }

    [Fact]
    public void NullIdentityIsRejected() =>
        Assert.Throws<ArgumentNullException>(() => TestIdentity.Parse(null!));
}

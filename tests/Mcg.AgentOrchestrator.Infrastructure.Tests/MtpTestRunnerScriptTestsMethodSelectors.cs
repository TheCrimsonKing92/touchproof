using static MtpTestRunnerScriptTests;

[Xunit.Collection("IsolatedProcessSpawningShardE")]
public sealed class MtpTestRunnerScriptTestsMethodSelectors
{
    private const string FixtureSource = """
        public sealed class MethodSelectorFixture
        {
            [Xunit.Trait("Category", "Selector"), Xunit.Fact(DisplayName = "selects_one_display")]
            public void SelectsOne() { }

            [Xunit.Fact]
            public void SelectsOneMore() { }
        }

        public sealed class MethodSelectorFixtureExtra
        {
            [Xunit.Fact]
            public void SelectsOne() { }
        }
        """;

    private static readonly ManagedTestDescriptor[] Catalog =
    [
        new("target", "selects_one_display", "MethodSelectorFixture", "SelectsOne", []),
        new("other-method", "other_method", "MethodSelectorFixture", "SelectsOneMore", []),
        new("sibling", "sibling_method", "MethodSelectorFixtureExtra", "SelectsOne", [])
    ];

    [Theory]
    [InlineData("FullyQualifiedName~MethodSelectorFixture.SelectsOne")]
    [InlineData("FullyQualifiedName=MethodSelectorFixture.SelectsOne")]
    public void ClassMethodFilter_GlobalDisplayNameFact_EmitsExactClassAndMethodArguments(string filter)
    {
        using var sandbox = ScriptSandbox.Create("success");
        WriteFixture(sandbox, FixtureSource);

        var result = sandbox.RunSummary(filter: filter);

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        var arguments = ReadFilterArguments(sandbox);
        Assert.Equal(["--filter-class", "MethodSelectorFixture", "--filter-method", "*.SelectsOne"], arguments);
        Assert.Equal("target", Assert.Single(MtpFilterArgumentSemantics.Select(arguments, Catalog)).Uid);
    }

    [Theory]
    [InlineData("FullyQualifiedName~DerivedAttributeFixture.SelectsOne", "OptInSelector")]
    [InlineData("FullyQualifiedName=DerivedAttributeFixture.SelectsOne", "OptInSelector")]
    [InlineData("FullyQualifiedName~DerivedAttributeFixture.SelectsOne", "global::OptInSelector")]
    [InlineData("FullyQualifiedName=DerivedAttributeFixture.SelectsOne", "global::OptInSelectorAttribute")]
    public void ClassMethodFilter_ProjectDeclaredFactSubclass_EmitsExactArguments(string filter, string attributeName)
    {
        using var sandbox = ScriptSandbox.Create("success");
        WriteFixture(sandbox, $$"""
            public sealed class DerivedAttributeFixture
            {
                [{{attributeName}}]
                [Xunit.Trait("Category", "Selector")]
                public void SelectsOne() { }
            }
            """);
        File.WriteAllText(Path.Combine(sandbox.Root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "OptInSelectorAttribute.cs"),
            "internal sealed class OptInSelectorAttribute : Xunit.FactAttribute { }");

        var result = sandbox.RunSummary(filter: filter);

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Equal(["--filter-class", "DerivedAttributeFixture", "--filter-method", "*.SelectsOne"], ReadFilterArguments(sandbox));
    }

    [Fact]
    public void ClassMethodFilter_NonTestAttributes_KeepClassTranslation()
    {
        using var sandbox = ScriptSandbox.Create("success");
        WriteFixture(sandbox, """
            internal sealed class HelperFactAttribute(int first, int second) : System.Attribute { }

            public sealed class HelperFixture
            {
                private const int Fact = 1;

                [HelperFact(0, Fact)]
                public void Helper() { }
            }
            """);

        var result = sandbox.RunSummary(filter: "FullyQualifiedName~HelperFixture.Helper");

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Equal(["--filter-class", "*HelperFixture.Helper*"], ReadFilterArguments(sandbox));
    }

    [Fact]
    public void ExactClassFilter_ExcludesSamePrefixSibling_WhileTildeKeepsWildcard()
    {
        using var sandbox = ScriptSandbox.Create("success");
        WriteFixture(sandbox, FixtureSource);

        var exact = sandbox.RunSummary(filter: "FullyQualifiedName=MethodSelectorFixture");
        Assert.True(exact.ExitCode == 0, exact.Stdout + exact.Stderr);
        var exactArguments = ReadFilterArguments(sandbox);
        Assert.Equal(["--filter-class", "MethodSelectorFixture"], exactArguments);
        Assert.Equal(["target", "other-method"], MtpFilterArgumentSemantics.Select(exactArguments, Catalog).Select(test => test.Uid));

        var wildcard = sandbox.RunSummary(filter: "FullyQualifiedName~MethodSelectorFixture");
        Assert.True(wildcard.ExitCode == 0, wildcard.Stdout + wildcard.Stderr);
        var wildcardArguments = ReadFilterArguments(sandbox);
        Assert.Equal(["--filter-class", "*MethodSelectorFixture*"], wildcardArguments);
        Assert.Equal(["target", "other-method", "sibling"], MtpFilterArgumentSemantics.Select(wildcardArguments, Catalog).Select(test => test.Uid));

        var exactMethod = sandbox.RunSummary(
            filter: "FullyQualifiedName=MethodSelectorFixture.SelectsOne&FullyQualifiedName!=MethodSelectorFixtureExtra");
        Assert.True(exactMethod.ExitCode == 0, exactMethod.Stdout + exactMethod.Stderr);
        var exactMethodArguments = ReadFilterArguments(sandbox);
        Assert.Equal(["--filter-class", "MethodSelectorFixture", "--filter-method", "*.SelectsOne",
            "--filter-not-class", "MethodSelectorFixtureExtra"], exactMethodArguments);
        Assert.Equal("target", Assert.Single(MtpFilterArgumentSemantics.Select(exactMethodArguments, Catalog)).Uid);
    }

    [Fact]
    public void NamespaceStyleFilter_KeepsClassTranslation_AndZeroTestsNamesAlternatives()
    {
        using var sandbox = ScriptSandbox.Create("zero");
        WriteFixture(sandbox, """
            namespace Tests.Infrastructure;

            public sealed class Fixture
            {
                [Xunit.Fact]
                public void Runs() { }
            }
            """);

        var result = sandbox.RunSummary(filter: "FullyQualifiedName~Tests.Infrastructure.Fixture");

        Assert.Equal(27, result.ExitCode);
        Assert.Equal(["--filter-class", "*Tests.Infrastructure.Fixture*"], ReadFilterArguments(sandbox));
        Assert.Contains("ZERO TESTS - filter matched no tests.", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("Name~Method", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName=Class", result.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("FullyQualifiedName~CollisionFixture.SelectsOne")]
    [InlineData("FullyQualifiedName=Tests.CollisionFixture.SelectsOne")]
    public void ConfirmedMethodPair_TakesPrecedenceOverClassOnlyTranslation(string filter)
    {
        using var sandbox = ScriptSandbox.Create("success");
        WriteFixture(sandbox, """
            namespace Tests
            {
                public sealed class CollisionFixture
                {
                    [Xunit.Fact]
                    public void SelectsOne() { }
                }
            }

            namespace CollisionFixture
            {
                public sealed class SelectsOne
                {
                    [Xunit.Fact]
                    public void Runs() { }
                }
            }
            """);

        var result = sandbox.RunSummary(filter: filter);

        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Equal(["--filter-class", "Tests.CollisionFixture", "--filter-method", "*.SelectsOne"], ReadFilterArguments(sandbox));
    }

    private static void WriteFixture(ScriptSandbox sandbox, string source) =>
        File.WriteAllText(Path.Combine(sandbox.Root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Fixture.cs"), source);

    private static string[] ReadFilterArguments(ScriptSandbox sandbox)
    {
        var arguments = File.ReadAllLines(sandbox.ArgumentLog);
        var first = Array.FindIndex(arguments, value => value.StartsWith("--filter-", StringComparison.Ordinal));
        Assert.True(first >= 0, "The managed runner must receive filter arguments.");
        return arguments.Skip(first).TakeWhile(value => value != "--timeout").ToArray();
    }
}

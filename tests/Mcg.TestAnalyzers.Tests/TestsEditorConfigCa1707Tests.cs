using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Mcg.TestAnalyzers.Tests;

[LiveTreeStructural]
public sealed class TestsEditorConfigCa1707Tests
{
    [Fact]
    public void Ca1707IsSuppressedForTestSourcesOnly()
    {
        var root = VerifiedRepositoryRoot.Find();
        var configPath = Path.Combine(root, ".editorconfig");
        var config = AnalyzerConfigSet.Create(ImmutableArray.Create(AnalyzerConfig.Parse(File.ReadAllText(configPath), configPath)));
        var testOptions = config.GetOptionsForSourcePath(Path.Combine(root, "tests", "Nested", "FixtureTests.cs")).TreeOptions;
        var sourceOptions = config.GetOptionsForSourcePath(Path.Combine(root, "src", "Nested", "Fixture.cs")).TreeOptions;

        Assert.Equal(ReportDiagnostic.Suppress, testOptions["ca1707"]);
        Assert.False(sourceOptions.ContainsKey("ca1707"));
        Assert.Equal(new[] { "ca1050", "ca1707" }, testOptions.Keys.Except(sourceOptions.Keys).Order(StringComparer.Ordinal));
        Assert.All(sourceOptions, option => Assert.Equal(option.Value, testOptions[option.Key]));
    }
}

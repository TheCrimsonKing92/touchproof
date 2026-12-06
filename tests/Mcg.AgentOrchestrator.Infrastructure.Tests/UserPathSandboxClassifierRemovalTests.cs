using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class UserPathSandboxClassifierRemovalTests
{
    private const string TestsRoot = @"C:\LocalLow\Temp\tests";
    private const string LocalLow = @"C:\LocalLow";
    private const string ExistingSandbox = LocalLow + @"\cbe-p-live\tools";
    private const string MissingTests = TestsRoot + @"\gone";
    private const string MissingBuild = LocalLow + @"\cbe-p-gone\tools";
    private const string QuotedTool = "\"C:\\Program Files\\工具\\bin\"";
    private const string PaddedTool = @"  C:\sdk\bin  ";
    private const string RelatedFolder = LocalLow + @"\other\cbe-p-tools";
    private const string Retained = ";" + ExistingSandbox + ";" + QuotedTool + ";" + PaddedTool + ";" + RelatedFolder + ";; ";

    private static readonly UserPathSandboxClassifier Classifier =
        new(new(TestsRoot, LocalLow), path => path == ExistingSandbox);

    [Theory]
    [InlineData(";" + ExistingSandbox + "; \"" + MissingTests + "\" ;" + QuotedTool + ";" + PaddedTool + ";" +
                MissingBuild + ";" + RelatedFolder + ";; ", Retained, 2)]
    [InlineData(MissingTests + ";" + MissingBuild, "", 2)]
    [InlineData(Retained, Retained, 0)]
    [InlineData("", "", 0)]
    public void RemoveStaleEntries_PreservesRawSurvivorsAndDropsCountedEntries(
        string raw, string expected, int staleCount)
    {
        var before = Classifier.Classify(raw);

        var cleaned = Classifier.RemoveStaleEntries(raw);

        var after = Classifier.Classify(cleaned);
        Assert.Equal(expected, cleaned);
        Assert.Equal(staleCount, before.StaleSandboxEntryCount);
        Assert.Equal(before.StaleSandboxEntryCount, before.EntryCount - after.EntryCount);
        Assert.Equal(0, after.StaleSandboxEntryCount);
    }
}

using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its temporary filesystem root.
public sealed class PlannerOutputContractTestProjectPathTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public void TestProjectRelativeStorageRetentionValues_AreAcceptedAndPreserved()
    {
        var root = CreateTempDirectory();
        WriteStorageRetentionFile(root, "StorageRetentionExplicitMtpRootNegativeControlTests.cs");
        WriteStorageRetentionFile(root, "HostSharedCacheOwnershipTests.cs");
        const string line = "Change the `Exemption.File` values to `StorageRetention/StorageRetentionExplicitMtpRootNegativeControlTests.cs`, `StorageRetention/HostSharedCacheOwnershipTests.cs`";

        var result = ResolveTargetLine(root, line);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
        Xunit.Assert.Contains(line, result.Plan, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void MarkedStringValue_AbsentEverywhere_IsAcceptedAndPreserved()
    {
        var root = CreateTempDirectory();
        const string unmarked = "- Compare the value `StorageRetention/Absent.cs`";
        const string marked = unmarked + " (string value).";

        var result = ResolveTargetLine(root, marked);
        var unmarkedResult = ResolveTargetLine(root, unmarked + ".");

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
        Xunit.Assert.Contains(marked, result.Plan, StringComparison.Ordinal);
        Xunit.Assert.False(unmarkedResult.Succeeded);
        Xunit.Assert.Contains("Offending citation: 'StorageRetention/Absent.cs'", unmarkedResult.Diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void UnresolvedUnmarkedStorageRetentionPath_IsRejected()
    {
        var root = CreateTempDirectory();
        WriteStorageRetentionFile(root, "Present.cs");
        const string line = "- Compare `StorageRetention/Present.cs` with `StorageRetention/Missing.cs`.";

        var result = ResolveTargetLine(root, line);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains(
            "target citation 'StorageRetention/Missing.cs' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("Offending citation: 'StorageRetention/Missing.cs'", result.Diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void PlannerDirective_AdvertisesStringValueMarker()
    {
        var directive = AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Planner)[0];

        Xunit.Assert.Contains("`(string value)`", directive, StringComparison.Ordinal);
    }

    private static void WriteStorageRetentionFile(string root, string fileName)
    {
        var directory = Path.Combine(root, "tests", "Mcg.Sample.Tests", "StorageRetention");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, fileName), string.Empty);
    }

    private static PlannerOutputContractResult ResolveTargetLine(string root, string line)
    {
        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var bodyStart = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        var targetBody = "\n\nInspect `PlannerOutputContract.Resolve` for target citation validation.\n" + line + "\n";
        var planWithTarget = plan[..bodyStart] + targetBody + plan[bodyEnd..];
        return PlannerOutputContract.Resolve(planWithTarget, string.Empty, root);
    }
}

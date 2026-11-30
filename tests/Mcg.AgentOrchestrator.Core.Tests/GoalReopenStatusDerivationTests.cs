using Xunit;

namespace Mcg.AgentOrchestrator.Core.Tests;

// Parallel-safe: the source scans only read files in the verified repository.
public sealed class GoalReopenStatusDerivationTests
{
    private const string LiteralActiveAssignment = @"\bSetStatus\s*\(\s*GoalStatus\s*\.\s*Active\s*\)";

    public static IEnumerable<(GoalStatus Current, string Reason)> ReopenCases { get; } =
        new (GoalStatus, string)[]
        {
            (GoalStatus.Draft, nameof(GoalReopenReason.Activate)),
            (GoalStatus.Active, nameof(GoalReopenReason.AddTask)),
            (GoalStatus.WaitingForHuman, nameof(GoalReopenReason.AddTask)),
            (GoalStatus.Verifying, nameof(GoalReopenReason.ReopenAfterInvalidatedAcceptance)),
            (GoalStatus.Verifying, nameof(GoalReopenReason.UnparkResumedAcceptanceEscalation)),
            (GoalStatus.Verified, nameof(GoalReopenReason.UnparkResumedAcceptanceEscalation)),
            (GoalStatus.Completed, nameof(GoalReopenReason.ReopenTerminalWithNonTerminalTasks)),
            (GoalStatus.Failed, nameof(GoalReopenReason.ReopenTerminalWithNonTerminalTasks)),
            (GoalStatus.AcceptanceFailed, nameof(GoalReopenReason.ReopenAcceptanceFailedWithRetry)),
            (GoalStatus.Verified, nameof(GoalReopenReason.ReopenVerifiedAfterTaskGraphRepair))
        };

    [Theory]
    [MemberData(nameof(ReopenCases))]
    public void DeriveReturnsActiveForEachReopenReason(GoalStatus current, string reason)
    {
        Assert.Equal(GoalStatus.Active, GoalReopenStatusDerivation.Derive(current, Enum.Parse<GoalReopenReason>(reason)));
    }

    [Fact]
    public void ReopenCasesCoverEveryDeclaredReason()
    {
        Assert.Equal(
            Enum.GetNames<GoalReopenReason>().Order(StringComparer.Ordinal),
            ReopenCases.Select(testCase => testCase.Reason).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DeriveRejectsAnUndefinedReopenReason()
    {
        Assert.Throws<ArgumentOutOfRangeException>("reason", () =>
            GoalReopenStatusDerivation.Derive(GoalStatus.Draft, (GoalReopenReason)99));
    }

    [Fact]
    public void GoalLifecycleHasNoLiteralActiveAssignments()
    {
        var path = Path.Combine(VerifiedRepositoryRoot.Find(), "src", "Mcg.AgentOrchestrator.Core",
            "Application", "AgentOrchestratorKernel.GoalLifecycle.cs");

        Assert.DoesNotMatch(LiteralActiveAssignment, File.ReadAllText(path));
    }

    [Fact]
    public void TaskGraphRepairHasNoLiteralActiveAssignments()
    {
        var path = Path.Combine(VerifiedRepositoryRoot.Find(), "src", "Mcg.AgentOrchestrator.Core",
            "Application", "TaskGraphRepair.cs");

        Assert.DoesNotMatch(LiteralActiveAssignment, File.ReadAllText(path));
    }

    [Fact]
    public void SourceScanDetectsLiteralActiveAssignmentsWithOrWithoutWhitespace()
    {
        Assert.Matches(LiteralActiveAssignment, "goal.SetStatus(GoalStatus.Active);");
        Assert.Matches(LiteralActiveAssignment, "goal.SetStatus (\n  GoalStatus . Active\n);");
    }
}

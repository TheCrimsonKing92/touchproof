using static AttributionPendingAssertions;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

internal sealed class AttributionPendingFixture : IDisposable
{
    internal const string Candidate = "1e5cd870aa0bab881ab4567ec0a9b0709b16fca7";
    internal const string Main = "d9ae043b5e51fedbf9234917f792dfbc71c93990";
    internal const string Attempt = "bound-failed-attempt";
    internal const string CheckName = "infrastructure tests process spawning";
    internal const string ClassName = "MtpTestRunnerScriptTestsWorkerBuildNoBuildBridge";
    internal static readonly string[] Identities = [
        ClassName + ".RealHelpersReuseWorkerBuildWithoutCompilation(fallbackSlot: True)",
        ClassName + ".RealHelpersReuseWorkerBuildWithoutCompilation(fallbackSlot: False)",
        ClassName + ".SnapshotRejectsIdentityChangedAfterSelection(mutation: \"source\", reason: \"Selected worker build identity changed while copyi\"···)"];
    internal string Root { get; } = ConductorDriverFixture.CreateTempDirectory();
    internal AgentOrchestratorKernel Kernel { get; }
    internal Goal Goal { get; }
    internal AcceptanceFailingTestIndex Index { get; }
    internal ApparatusRedGate Gate { get; }
    internal AcceptanceCheckResult Check { get; set; }
    internal AcceptanceVerificationSummary Summary => new(false, [Check], FailedChecks: [Check.Name],
        BranchHeadSha: Candidate, MainHeadSha: Main, AttemptId: Attempt);

    internal AttributionPendingFixture(int cap = 2, bool firstIdentityHasHistory = true)
    {
        (Kernel, Goal) = SimpleGoal();
        PassVerification(Kernel, Goal, Goal.Tasks.Single());
        var source = Path.Combine(Root, "tests", "Sample.Tests", ClassName + ".cs");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, $"public sealed class {ClassName} {{ }}");
        var first = WriteTrx("first.trx", Identities.Select(identity => (identity, "Failed")));
        var rerun = WriteTrx("rerun.trx", Identities.Select((identity, i) => (identity, i < 2 ? "Failed" : "Passed"))
            .Concat([(ClassName + ".SnapshotRejectsIdentityChangedAfterSelection(mutation: \"closure\")", "Passed"),
                     (ClassName + ".SnapshotRejectsIdentityChangedAfterSelection(mutation: \"receipt\")", "Passed")]));
        Check = new(CheckName, false, 1, TimeoutMessage, TestResultPaths: [first, rerun],
            TestResultAttemptId: Attempt, TestResultRunOrdinal: 1, FailingTestIdentities: Identities,
            ExecutedTestCount: 5, CompletionDecision: new(false, "failing-trx", false, 1, 5, 5, "Failed"),
            TestProjectPath: "tests/Sample.Tests/Sample.Tests.csproj",
            FailingTestAttributions: Identities.Take(2).Select(identity => new AcceptanceTestFailureAttribution(
                identity, AcceptanceTestFailureOrigin.Unattributed, BaselineUnavailable)).ToArray())
        {
            LaneRerun = new($"{Attempt}:infrastructure-tests-process-spawning:0", [first], Identities, "failing-trx",
                $"{Attempt}:infrastructure-tests-process-spawning:1", [rerun], Identities.Take(2).ToArray(), "failing-trx", "confirmed-failure")
        };
        Check = AcceptanceLaneRerunAttributionReader.Attach(Check, Goal.Id.Value, Candidate, Main);
        var now = DateTimeOffset.Parse("2026-10-20T09:45:00Z", null);
        Index = new(Path.Combine(Root, "failing-index.jsonl"));
        Index.Append(Identities.Where((_, i) => firstIdentityHasHistory || i != 0)
            .Select(identity => new AcceptanceFailingTestIndexRecord(
            AcceptanceFailingTestIndex.ContractVersion, AcceptanceFailingTestIndexKinds.GateFailure,
            "other-goal", now.AddHours(-1), CheckName: CheckName, TestIdentity: identity,
            ResolvedSourcePath: "tests/Sample.Tests/" + ClassName + ".cs", InsideChangedPaths: false,
            MessageFingerprint: AcceptanceFailingTestIndex.ComputeMessageFingerprint(TimeoutMessage))).ToArray(), now);
        Gate = new(Index, _ => Root, () => now, perGoalRegateCap: cap);
    }

    internal string WriteTrx(string name, IEnumerable<(string Identity, string Outcome)> rows)
    {
        var path = Path.Combine(Root, name);
        new XDocument(new XElement("TestRun", new XAttribute("id", Guid.NewGuid()),
            new XElement("Results", rows.Select(row => new XElement("UnitTestResult",
                new XAttribute("testName", row.Identity), new XAttribute("outcome", row.Outcome),
                new XElement("Output", new XElement("ErrorInfo", new XElement("Message", TimeoutMessage)))))))).Save(path);
        return path;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

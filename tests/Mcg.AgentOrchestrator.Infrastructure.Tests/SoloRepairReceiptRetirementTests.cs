using System.Security.Cryptography;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = SoloRepairFindingRetirementTests.Scenario;

// Parallel-safe: each scenario owns its repository and store.
public sealed class SoloRepairReceiptRetirementTests
{
    private const string ReceiptId = "focused-current-candidate";

    [Fact]
    public void ReceiptOnCurrentCandidateRetiresOlderFindingWithoutHold()
    {
        using var scenario = new Scenario();
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        RecordReceipt(scenario, WriteReceipt(scenario));

        AssertRetiredWithoutHold(scenario, finding, ReceiptId);
    }

    [Theory]
    [InlineData("receipt on finding candidate")]
    [InlineData("different identity")]
    [InlineData("receipt not passed")]
    [InlineData("hash mismatch")]
    [InlineData("receipt not accepted")]
    [InlineData("non-green candidate arm")]
    [InlineData("ambiguous candidate arm")]
    public void KeepsFindingOpenWithoutQualifyingReceipt(string missingEvidence)
    {
        using var scenario = new Scenario();
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        var receipt = WriteReceipt(scenario,
            candidate: missingEvidence == "receipt on finding candidate" ? finding.Candidate : scenario.Candidate,
            testName: missingEvidence == "different identity" ? "Fails(value: 2)" : "Fails(value: 1)",
            receiptId: "nonqualifying-receipt");
        var arm = Assert.Single(receipt.Arms!);
        receipt = missingEvidence switch
        {
            "receipt not passed" => receipt with { Passed = false },
            "receipt not accepted" => receipt with { Accepted = false },
            "non-green candidate arm" => receipt with { Arms = [arm with { Disposition = FindingEvidenceArmDisposition.Inconclusive }] },
            "ambiguous candidate arm" => receipt with { Arms = [arm, arm] },
            _ => receipt
        };
        if (missingEvidence == "hash mismatch")
        {
            var path = Assert.Single(arm.TestResultPaths!);
            File.WriteAllText(path, File.ReadAllText(path).Replace("<!-- A -->", "<!-- B -->", StringComparison.Ordinal));
        }
        RecordReceipt(scenario, receipt);

        var result = Assert.IsType<ConductorAdvanceResult>(scenario.Advance());
        SoloRepairWorkflowTests.AssertHold(result, SoloHoldReasons.RepairPending);
        Assert.Equal(finding.Key, Assert.Single(scenario.Launches).Finding.Key);
        Assert.Equal(finding.Key, Assert.Single(scenario.Store.ReadFindings(scenario.Goal.Id.Value)).Key);
        Assert.Empty(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));

        RecordReceipt(scenario, WriteReceipt(scenario));
        Assert.Null(scenario.Advance());
        var retired = Assert.Single(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.Equal(finding.Key, retired.Finding.Key);
        Assert.Equal(ReceiptId, retired.SupersedingAttempt);
    }

    [Fact]
    public void ReceiptRetiresFindingWhenJournalIsUnreadable()
    {
        using var scenario = new Scenario();
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        RecordReceipt(scenario, WriteReceipt(scenario));

        var workspace = OrchestratorWorkspace.ForProject("solo-repair-test", Path.Combine(scenario.Root, "repo"),
            integrationBranch: "main", dataRootDirectory: Path.Combine(scenario.Root, "data"));
        var journalPath = GoalOperationJournal.PathFor(workspace.ExecutionDirectory, scenario.Goal.Id);
        File.AppendAllLines(journalPath, ["malformed journal entry"]);
        Assert.Throws<FormatException>(() => GoalOperationJournal.ReadStrict(workspace.ExecutionDirectory, scenario.Goal.Id));

        AssertRetiredWithoutHold(scenario, finding, ReceiptId);
    }

    [Fact]
    public void GateJournalRetiresFindingWithoutReceipt()
    {
        using var scenario = new Scenario();
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        scenario.RecordGate("passing-gate");
        Assert.Empty(scenario.Goal.Tasks.SelectMany(task => task.VerificationHistory)
            .SelectMany(record => record.FindingEvidenceReceipts ?? []));

        AssertRetiredWithoutHold(scenario, finding, "passing-gate");
    }

    private static void AssertRetiredWithoutHold(Scenario scenario, SoloRepairFinding finding, string supersedingAttempt)
    {
        Assert.Null(scenario.Advance());
        Assert.Empty(scenario.Launches);
        Assert.Empty(scenario.Store.ReadFindings(scenario.Goal.Id.Value));
        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var retired = Assert.Single(reopened.ReadRetiredFindings(scenario.Goal.Id.Value));
        Assert.Equal(finding.Key, retired.Finding.Key);
        Assert.Equal(supersedingAttempt, retired.SupersedingAttempt);
    }

    private static FindingEvidenceReceipt WriteReceipt(Scenario scenario, string? candidate = null,
        string testName = "Fails(value: 1)", string receiptId = ReceiptId)
    {
        candidate ??= scenario.Candidate;
        const string testClass = "Sample.Tests.SoloTests";
        var path = Path.Combine(scenario.Root, $"{receiptId}.trx");
        File.WriteAllText(path, $$"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <!-- A -->
              <TestDefinitions><UnitTest id="first"><TestMethod className="{{testClass}}" name="Fails" /></UnitTest></TestDefinitions>
              <Results><UnitTestResult testId="first" testName="{{testName}}" outcome="Passed" /></Results>
              <ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            </TestRun>
            """);
        var bytes = File.ReadAllBytes(path);
        var arm = new FindingEvidenceArmReceipt(FindingEvidenceArm.Candidate, candidate, FindingEvidenceArmDisposition.Green,
            Accepted: true, Passed: true, Summary: "Focused test passed.", ExecutedTestCount: 1, TestResultPaths: [path],
            ReceiptArtifacts: [new("trx", path, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length)]);
        return new(receiptId, candidate, new([new("Sample.Tests", testClass)]),
            Accepted: true, Passed: true, Summary: "Focused test passed.", Arms: [arm]);
    }

    private static void RecordReceipt(Scenario scenario, FindingEvidenceReceipt receipt) =>
        scenario.Goal.Tasks.Single().RecordVerification(new("focused verification", scenario.Root, 0, "", "",
            DateTimeOffset.UnixEpoch, FindingEvidenceReceipts: [receipt]));
}

using Mcg.AgentOrchestrator.Core;
using Xunit;

// Parallel-safe: fixed in-memory records, no shared state or processes.
public sealed class IncompleteScopeReceiptBlockerTests
{
    [Fact]
    public void IncompleteScopeReceipt_KeepsWholeBlockerPath()
    {
        const string path = "tests/Synthetic.Receipt.Tests/IncompleteScopeReceiptFixtureDefaults.cs";
        const string prefix = "exact-blocker - assigned scope excludes the required fixture ";
        const string blocker = prefix + path + "; edit required";
        Assert.True(prefix.Length < 80 && prefix.Length + path.Length > 80);

        var task = new TaskSpec(TaskId.New(), "Implement feature", AgentRole.Developer);
        var stdout = $"WORKER_RESULT:\nblockers: {blocker}\nassigned_scope_complete: false\nEND_WORKER_RESULT";
        var verification = new TaskVerificationRecord(
            "cmd", @"C:\repo", 0, stdout, string.Empty, DateTimeOffset.UnixEpoch,
            WorkerResultPresent: true, AssignedScopeComplete: false);

        var receipt = DispatchFailureClassifier.Classify(task, verification, workerResultPresent: true).ClassifierReceipt;

        Assert.Equal("incomplete-scope-declaration", TaskOutcomeClassifier.TryExtractRule(receipt));
        Assert.Contains($"worker_result=present(blockers={prefix}{path}, edit required); commit=", receipt, StringComparison.Ordinal);
    }

    [Fact]
    public void OtherRuleReceipt_KeepsEightyCharacterBlockerCut()
    {
        const string blocker = "exact-blocker - build failed; see the detailed compiler diagnostics in the verification log";
        Assert.True(blocker.Length > 80);
        var task = new TaskSpec(TaskId.New(), "Verify feature", AgentRole.Tester);
        var stdout = $"WORKER_RESULT:\nblockers: {blocker}\ncommit: none\nEND_WORKER_RESULT";
        var verification = new TaskVerificationRecord(
            "cmd", @"C:\repo", 1, stdout, string.Empty, DateTimeOffset.UnixEpoch,
            WorkerResultPresent: true);

        var receipt = DispatchFailureClassifier.Classify(task, verification, workerResultPresent: true).ClassifierReceipt;

        Assert.Equal("tester-worker-result-blocker", TaskOutcomeClassifier.TryExtractRule(receipt));
        var expected = blocker.Replace(';', ',')[..80];
        Assert.Contains($"worker_result=present(blockers={expected}); commit=", receipt, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', receipt);
        Assert.DoesNotContain('\n', receipt);
    }
}

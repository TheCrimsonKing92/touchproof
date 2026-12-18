using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Each case owns its database and TRX files; the process-wide TRX cache requires serial execution.
[Collection("TrxCoherenceCache")]
public sealed class MergeTrainAcceptanceStoreEvidenceOrderTests
{
    // 2026-12-18: trains with 134 and 135 TRX files were stored as 00-..99-, 100-.. and
    // failed the sorted-path check, so neither passed train could land.
    [Theory]
    [InlineData(3)]
    [InlineData(101)]
    public void SaveGateReceipt_RetainedEvidenceStaysAuthoritativeAtAnyTrxCount(int trxCount)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"train-evidence-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            TrxCoherenceCache.Reset();
            var store = new MergeTrainAcceptanceStore(Path.Combine(directory, "merge-train-acceptance.db"));
            var sources = Enumerable.Range(0, trxCount).Select(index =>
            {
                var path = Path.Combine(directory, $"lane-{index}.trx");
                File.WriteAllText(path, PassingTrx($"Lane{index}"));
                return path;
            }).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var identity = MergeTrainIdentity.Create(
                [Binding('a'), Binding('b')], new string('f', 40), new string('1', 40), "manifest-v1");

            var stored = store.SaveGateReceipt(new MergeTrainReceipt(
                "order-receipt", identity, MergeTrainGateOutcome.Passed, DateTimeOffset.UnixEpoch,
                1, [], 0, sources, ValidForLanding: true));

            Assert.Equal(trxCount, stored.GateTestResultPaths.Count);
            Assert.True(AcceptanceCohortGateEvidence.HasCoherentTrxEvidence(stored.GateTestResultPaths));
            Assert.True(stored.HasAuthoritativeLandingEvidence);
        }
        finally
        {
            TrxCoherenceCache.Reset();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void PostGateProjection_UnverifiablePassedReceipt_IsInvalidatedInsteadOfLanded()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"train-evidence-unverifiable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            TrxCoherenceCache.Reset();
            var store = new MergeTrainAcceptanceStore(Path.Combine(directory, "merge-train-acceptance.db"));
            var source = Path.Combine(directory, "lane.trx");
            File.WriteAllText(source, PassingTrx("Lane"));
            var identity = MergeTrainIdentity.Create(
                [Binding('a'), Binding('b')], new string('f', 40), new string('1', 40), "manifest-v1");
            var stored = store.SaveGateReceipt(new MergeTrainReceipt(
                "unverifiable-receipt", identity, MergeTrainGateOutcome.Passed, DateTimeOffset.UnixEpoch,
                1, [], 0, [source], ValidForLanding: true));
            File.AppendAllText(stored.GateTestResultPaths[0], "<!-- changed after capture -->");
            TrxCoherenceCache.Reset();
            Assert.False(stored.HasAuthoritativeLandingEvidence);

            var invalidated = Mcg.AgentOrchestrator.App.Orchestration.MergeTrainPostGateProjection.InvalidateIfChanged(
                store, identity.Value, [], [], _ => throw new InvalidOperationException("projection not reached"), stored);

            Assert.NotNull(invalidated);
            Assert.Contains("LandingEvidenceUnverifiable", invalidated.Value.Detail, StringComparison.Ordinal);
            Assert.Equal(MergeTrainInvalidationReason.LandingEvidenceUnverifiable,
                store.TryReadInvalidation(identity.Value)?.Reason);
        }
        finally
        {
            TrxCoherenceCache.Reset();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static MergeTrainMemberBinding Binding(char goal) => new(
        new GoalId(new string(goal, 32)), new string(goal, 40), new string(goal, 40),
        ["src/Example.cs"], [], ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
        "Clean", "NoConflictsDetected", new string(goal, 40));

    private static string PassingTrx(string testName) => $$"""
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results><UnitTestResult testName="{{testName}}" outcome="Passed" /></Results>
          <ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
        </TestRun>
        """;
}

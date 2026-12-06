using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: uses in-memory verification results, projections and receipts.
public sealed class AcceptanceCohortBuildDiagnosticsTests
{
    private const string LaneName = "provider environment tests";
    private const string LinkedFileError =
        "InProcessGitFunnel.cs(190,20): error CS0103: The name 'InProcessGitShowReadForms' does not exist in the current context [Mcg.AgentOrchestrator.Infrastructure.StorageRetention.Tests.csproj]";
    private const string CompilerLockError =
        "CSC : error CS2012: Cannot open 'tests.dll' for writing: it is being used by another process.";

    [Fact]
    public void Classify_LinkedFileCs0103WithoutTrx_ResolvesFailedTrainOutcome()
    {
        var result = VerificationWithLaneTail($"Build FAILED.\r\n{LinkedFileError}  \r\n1 Error(s)");
        var classified = AcceptanceCohortVerificationClassifier.ClassifyCohortVerificationResultWithPaths(
            result, allowNormalized: false);

        Assert.Equal(AcceptanceCohortGateOutcome.Failed, classified.Classification.Outcome);
        Assert.Null(classified.Classification.InfrastructureReasonCode);
        Assert.Null(classified.Classification.InfrastructureDetail);
        Assert.Empty(classified.NormalizedTestResultPaths);
        Assert.Equal(LinkedFileError, Assert.Single(AcceptanceCohortBuildDiagnostics.FindCompilerErrorLines(result)));
        Assert.Equal(MergeTrainGateOutcome.Failed, MergeTrainTimeoutAttribution.ResolveGateOutcome(
            classified.Classification, classified.NormalizedTestResultPaths, string.Empty, []));
    }

    [Fact]
    public void FailedUnattributedThreeMemberReceipt_FingerprintsEveryMemberPair()
    {
        var main = new string('a', 40);
        GateReadyCandidateProjection[] members =
        [
            MergeTrainUnattributedFailureSuppressionTests.CreateProjection('1', main, "own-change-1"),
            MergeTrainUnattributedFailureSuppressionTests.CreateProjection('2', main),
            MergeTrainUnattributedFailureSuppressionTests.CreateProjection('3', main)
        ];
        var bindings = new ConductorMergeTrainSelection(members).BindMembers()
            .Select(member => member.WithRebasedHead(member.BranchRevision)).ToArray();
        var identity = MergeTrainIdentity.Create(bindings, main, new string('b', 40), "manifest");
        var result = VerificationWithLaneTail(LinkedFileError);
        var classified = AcceptanceCohortVerificationClassifier.ClassifyCohortVerificationResultWithPaths(
            result, allowNormalized: false);
        var outcome = MergeTrainTimeoutAttribution.ResolveGateOutcome(
            classified.Classification, classified.NormalizedTestResultPaths, string.Empty, bindings);
        var receipt = new MergeTrainReceipt("receipt", identity, outcome, DateTimeOffset.UnixEpoch, 0,
            [LaneName], result.ExitCode, classified.NormalizedTestResultPaths);

        Assert.Equal(MergeTrainGateOutcome.Failed, receipt.Outcome);
        MergeTrainUnattributedFailureSuppressionTests.AssertAllPairs(members,
            MergeTrainUnattributedFailureSuppression.PairFingerprints(members, receipt, attributed: null));
    }

    [Fact]
    public void Classify_FailureWithoutCompilerErrorOrTrx_PreservesTrxEvidenceIncoherent() =>
        AssertInfrastructureFailure(VerificationWithLaneTail("Test host exited before writing TRX."),
            AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent);

    [Fact]
    public void Classify_Cs2012FileInUseLock_RemainsInfrastructureFailure() =>
        AssertInfrastructureFailure(VerificationWithLaneTail($"{CompilerLockError}\n{LinkedFileError}"),
            AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent);

    [Fact]
    public void Classify_SkippedVerificationWithCompilerError_RemainsVerificationSkipped() =>
        AssertInfrastructureFailure(VerificationWithLaneTail(LinkedFileError) with { Skipped = true },
            AcceptanceCohortInfrastructureReasonCodes.VerificationSkipped);

    [Fact]
    public void Classify_MissingExitCodeWithCompilerError_RemainsExitCodeMissing() =>
        AssertInfrastructureFailure(VerificationWithLaneTail(LinkedFileError) with { ExitCode = null },
            AcceptanceCohortInfrastructureReasonCodes.ExitCodeMissing);

    [Fact]
    public void Classify_ZeroExitCodeWithCompilerError_PreservesTrxEvidenceIncoherent() =>
        AssertInfrastructureFailure(VerificationWithLaneTail(LinkedFileError) with { ExitCode = 0 },
            AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent);

    [Fact]
    public void FindCompilerErrorLines_PassingOrAdvisoryChecks_ReturnsNone()
    {
        var result = new AcceptanceVerificationResult(false, false, 1, LinkedFileError,
            Checks: [new("passing", true, 0, LinkedFileError), new("advisory", false, 1, LinkedFileError, Advisory: true)]);

        Assert.Empty(AcceptanceCohortBuildDiagnostics.FindCompilerErrorLines(result));
    }

    [Fact]
    public void FindCompilerErrorLines_LockInAnotherCheck_PreservesIndependentDiagnostic()
    {
        const string independentError = "CSC : error CS2012: Cannot open 'other.dll' for writing: access denied.";
        var result = new AcceptanceVerificationResult(false, false, 1, null, Checks:
            [new("locked", false, 1, $"{CompilerLockError}\n{LinkedFileError}"),
             new("independent", false, 1, independentError)]);

        Assert.Equal(independentError, Assert.Single(AcceptanceCohortBuildDiagnostics.FindCompilerErrorLines(result)));
    }

    [Fact]
    public void Classify_SourceSizeAndOwnerProtectedPrecedence_Unchanged()
    {
        var ownerProtected = new AcceptanceVerificationResult(false, false, 1, null, Checks:
            [new("owner-protected configuration", false, 1, "Protected setting changed."),
             new(LaneName, false, 1, LinkedFileError)]);

        AssertInfrastructureFailure(ownerProtected, AcceptanceCohortInfrastructureReasonCodes.OwnerProtectedConfiguration);
        var sourceSize = ownerProtected with
        {
            Checks = [new(SourceSizeRatchetPreflight.CheckName, false, 1, "Source size limit exceeded."),
                       .. ownerProtected.Checks!]
        };
        Assert.Equal(AcceptanceCohortGateOutcome.Failed,
            AcceptanceCohortVerificationClassifier.ClassifyCohortVerificationResult(sourceSize).Outcome);
    }

    private static AcceptanceVerificationResult VerificationWithLaneTail(string tail) =>
        new(false, false, 1, "Lane exited with code 1.", Checks: [new(LaneName, false, 1, tail)], TestResultPaths: []);

    private static void AssertInfrastructureFailure(AcceptanceVerificationResult result, string reason)
    {
        var classified = AcceptanceCohortVerificationClassifier.ClassifyCohortVerificationResultWithPaths(
            result, allowNormalized: false);

        Assert.Equal(AcceptanceCohortGateOutcome.InfrastructureFailure, classified.Classification.Outcome);
        Assert.Equal(reason, classified.Classification.InfrastructureReasonCode);
    }
}

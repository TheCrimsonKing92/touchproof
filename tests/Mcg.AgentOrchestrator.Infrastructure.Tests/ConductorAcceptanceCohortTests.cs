using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorAcceptanceCohortTests
{
    private const string MainRevision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Identity_IsStableLengthPrefixedAndMemberOrderSensitive()
    {
        var first = Binding("11111111111111111111111111111111", 'b', "a:b", "resource:a");
        var second = Binding("22222222222222222222222222222222", 'c', "a", "b:resource:a");

        var identity = AcceptanceCohortIdentity.Create(
            [first, second],
            MainRevision,
            "dddddddddddddddddddddddddddddddddddddddd",
            "manifest-v1");
        var repeated = AcceptanceCohortIdentity.Create(
            [first, second],
            MainRevision,
            "dddddddddddddddddddddddddddddddddddddddd",
            "manifest-v1");
        var reversed = AcceptanceCohortIdentity.Create(
            [second, first],
            MainRevision,
            "dddddddddddddddddddddddddddddddddddddddd",
            "manifest-v1");

        Assert.Equal(identity.Value, repeated.Value);
        Assert.StartsWith($"{AcceptanceCohortIdentity.Version}-", identity.Value, StringComparison.Ordinal);
        Assert.Equal(AcceptanceCohortIdentity.Version.Length + 1 + 64, identity.Value.Length);
        Assert.NotEqual(identity.Value, reversed.Value);
    }

    [Fact]
    public void Identity_BindsLandingScopeAndResources()
    {
        var first = Binding("11111111111111111111111111111111", 'b', "src/A.cs", "resource:a");
        var second = Binding("22222222222222222222222222222222", 'c', "tests/B.cs", "resource:b");
        var changedPath = Binding("11111111111111111111111111111111", 'b', "src/Changed.cs", "resource:a");
        var changedResource = Binding("11111111111111111111111111111111", 'b', "src/A.cs", "resource:changed");
        var changedRisk = Binding(
            "11111111111111111111111111111111", 'b', "src/A.cs", "resource:a", ChangeRiskTier.Security);
        var changedPromotion = Binding(
            "11111111111111111111111111111111", 'b', "src/A.cs", "resource:a",
            promotion: ConductorTransitionDecision.Escalate);
        var changedMerge = Binding(
            "11111111111111111111111111111111", 'b', "src/A.cs", "resource:a",
            mergeStatus: "Conflict", mergeReason: "ConflictsDetected");

        var original = AcceptanceCohortIdentity.Create(
            [first, second], MainRevision, new string('d', 40), "manifest-v1");
        var withChangedPath = AcceptanceCohortIdentity.Create(
            [changedPath, second], MainRevision, new string('d', 40), "manifest-v1");
        var withChangedResource = AcceptanceCohortIdentity.Create(
            [changedResource, second], MainRevision, new string('d', 40), "manifest-v1");
        var withChangedRisk = AcceptanceCohortIdentity.Create(
            [changedRisk, second], MainRevision, new string('d', 40), "manifest-v1");
        var withChangedPromotion = AcceptanceCohortIdentity.Create(
            [changedPromotion, second], MainRevision, new string('d', 40), "manifest-v1");
        var withChangedMerge = AcceptanceCohortIdentity.Create(
            [changedMerge, second], MainRevision, new string('d', 40), "manifest-v1");

        Assert.NotEqual(original.Value, withChangedPath.Value);
        Assert.NotEqual(original.Value, withChangedResource.Value);
        Assert.NotEqual(original.Value, withChangedRisk.Value);
        Assert.NotEqual(original.Value, withChangedPromotion.Value);
        Assert.NotEqual(original.Value, withChangedMerge.Value);
    }

    [Fact]
    public void Identity_RequiresExactlyTwoDistinctMembers()
    {
        var member = Binding("11111111111111111111111111111111", 'b', "src/A.cs", "resource:a");

        Assert.Throws<ArgumentException>(() => AcceptanceCohortIdentity.Create(
            [member], MainRevision, "dddddddddddddddddddddddddddddddddddddddd", "manifest-v1"));
        Assert.Throws<ArgumentException>(() => AcceptanceCohortIdentity.Create(
            [member, member], MainRevision, "dddddddddddddddddddddddddddddddddddddddd", "manifest-v1"));
    }

    [Fact]
    public void PassingGateRequiresParseableTrxEvidence()
    {
        var trx = Path.Combine(Path.GetTempPath(), $"cohort-{Guid.NewGuid():N}.trx");
        try
        {
            Assert.Equal(
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true, Skipped: false, ExitCode: 0, OutputTail: null)));
            File.WriteAllText(trx, "not xml");
            Assert.Equal(
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true, Skipped: false, ExitCode: 0, OutputTail: null, TestResultPaths: [trx])));
            File.WriteAllText(trx, "<TestRun />");
            Assert.Equal(
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true, Skipped: false, ExitCode: 0, OutputTail: null, TestResultPaths: [trx])));
            File.WriteAllText(trx, ValidPassingTrx());
            Assert.Equal(
                AcceptanceCohortGateOutcome.Passed,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true, Skipped: false, ExitCode: 0, OutputTail: null, TestResultPaths: [trx])));
        }
        finally
        {
            if (File.Exists(trx)) File.Delete(trx);
        }
    }

    [Theory]
    [InlineData("Error")]
    [InlineData("Aborted")]
    [InlineData("Timeout")]
    [InlineData("NotExecuted")]
    public void NonVerdictTrxOutcome_IsInfrastructureFailure(string outcome)
    {
        var trx = Path.Combine(Path.GetTempPath(), $"cohort-nonverdict-{Guid.NewGuid():N}.trx");
        try
        {
            File.WriteAllText(trx, TrxWithOutcome(outcome));

            Assert.Equal(
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true,
                    Skipped: false,
                    ExitCode: 0,
                    OutputTail: null,
                    TestResultPaths: [trx])));
        }
        finally
        {
            if (File.Exists(trx)) File.Delete(trx);
        }
    }

    [Fact]
    public void SkippedRowWithMatchingCounters_IsPassed()
    {
        var trx = Path.Combine(Path.GetTempPath(), $"cohort-skipped-{Guid.NewGuid():N}.trx");
        try
        {
            File.WriteAllText(trx, TrxWithSkippedRow(executed: 1));

            Assert.Equal(
                AcceptanceCohortGateOutcome.Passed,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true,
                    Skipped: false,
                    ExitCode: 0,
                    OutputTail: null,
                    TestResultPaths: [trx])));
        }
        finally
        {
            if (File.Exists(trx)) File.Delete(trx);
        }
    }

    [Fact]
    public void SkippedRowCountedAsExecuted_IsInfrastructureFailure()
    {
        var trx = Path.Combine(Path.GetTempPath(), $"cohort-skipped-miscounted-{Guid.NewGuid():N}.trx");
        try
        {
            File.WriteAllText(trx, TrxWithSkippedRow(executed: 2));

            Assert.Equal(
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true,
                    Skipped: false,
                    ExitCode: 0,
                    OutputTail: null,
                    TestResultPaths: [trx])));
        }
        finally
        {
            if (File.Exists(trx)) File.Delete(trx);
        }
    }

    [Fact]
    public void NonVerdictRowAlongsideCoherentCounters_IsInfrastructureFailure()
    {
        var trx = Path.Combine(Path.GetTempPath(), $"cohort-skipped-plus-error-{Guid.NewGuid():N}.trx");
        try
        {
            File.WriteAllText(trx, TrxWithSkippedAndErrorRows());

            Assert.Equal(
                AcceptanceCohortGateOutcome.InfrastructureFailure,
                ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                    Passed: true,
                    Skipped: false,
                    ExitCode: 0,
                    OutputTail: null,
                    TestResultPaths: [trx])));
        }
        finally
        {
            if (File.Exists(trx)) File.Delete(trx);
        }
    }

    private static string ValidPassingTrx() => """
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="1" testName="Passes" outcome="Passed" />
          </Results>
          <ResultSummary outcome="Completed">
            <Counters total="1" executed="1" passed="1" failed="0" />
          </ResultSummary>
        </TestRun>
        """;

    private static string TrxWithOutcome(string outcome) => $"""
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="1" testName="NonVerdict" outcome="{outcome}" />
          </Results>
          <ResultSummary outcome="Completed">
            <Counters total="1" executed="1" passed="0" failed="0" />
          </ResultSummary>
        </TestRun>
        """;

    private static string TrxWithSkippedRow(int executed) => $"""
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="1" testName="Passes" outcome="Passed" />
            <UnitTestResult testId="2" testName="SkippedOptIn" outcome="NotExecuted" />
          </Results>
          <ResultSummary outcome="Completed">
            <Counters total="2" executed="{executed}" passed="1" failed="0" />
          </ResultSummary>
        </TestRun>
        """;

    private static string TrxWithSkippedAndErrorRows() => """
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="1" testName="Passes" outcome="Passed" />
            <UnitTestResult testId="2" testName="SkippedOptIn" outcome="NotExecuted" />
            <UnitTestResult testId="3" testName="Errored" outcome="Error" />
          </Results>
          <ResultSummary outcome="Completed">
            <Counters total="2" executed="1" passed="1" failed="0" />
          </ResultSummary>
        </TestRun>
        """;

    [Fact]
    public void FailedGateWithoutTrxIsInfrastructureFailure()
    {
        Assert.Equal(
            AcceptanceCohortGateOutcome.InfrastructureFailure,
            ConductorDriver.ClassifyCohortVerification(new AcceptanceVerificationResult(
                Passed: false,
                Skipped: false,
                ExitCode: 1,
                OutputTail: "runner returned no result artifact")));
    }

    [Fact]
    public void InfrastructureCases_CarryStableReasonCodes()
    {
        var classifications = new[]
        {
            ConductorDriver.ClassifyCohortVerificationResult(new AcceptanceVerificationResult(
                Passed: false, Skipped: true, ExitCode: null, OutputTail: "skipped")),
            ConductorDriver.ClassifyCohortVerificationResult(new AcceptanceVerificationResult(
                Passed: false, Skipped: false, ExitCode: null, OutputTail: "missing exit")),
            ConductorDriver.ClassifyCohortVerificationResult(new AcceptanceVerificationResult(
                Passed: false, Skipped: false, ExitCode: 1, OutputTail: "bad path", TestResultPaths: ["bad\0path.trx"])),
            ConductorDriver.ClassifyCohortVerificationResult(new AcceptanceVerificationResult(
                Passed: false, Skipped: false, ExitCode: 1, OutputTail: "missing trx")),
            ConductorDriver.ClassifyCohortInfrastructureException(
                new AcceptanceInfrastructureDeferredException("stable-slot-unavailable", 23, "busy")),
            ConductorDriver.ClassifyCohortInfrastructureException(
                new DotnetBuildSlotsBusyException(new DotnetBuildLeaseAcquisition.SlotsBusy("cohort", []))),
            ConductorDriver.ClassifyCohortInfrastructureException(
                new BuildLockBlockedException(new BuildLockAttribution("locked.dll", [], "test"))),
            ConductorDriver.ClassifyCohortInfrastructureException(new OperationCanceledException("cancelled")),
            ConductorDriver.ClassifyCohortInfrastructureException(new IOException("io")),
            ConductorDriver.ClassifyCohortInfrastructureException(new InvalidDataException("invalid"))
        };

        Assert.Equal(
        [
            AcceptanceCohortInfrastructureReasonCodes.VerificationSkipped,
            AcceptanceCohortInfrastructureReasonCodes.ExitCodeMissing,
            AcceptanceCohortInfrastructureReasonCodes.ResultPathInvalid,
            AcceptanceCohortInfrastructureReasonCodes.TrxEvidenceIncoherent,
            "stable-slot-unavailable",
            AcceptanceCohortInfrastructureReasonCodes.DotnetBuildSlotsBusy,
            AcceptanceCohortInfrastructureReasonCodes.BuildLockBlocked,
            AcceptanceCohortInfrastructureReasonCodes.OperationCancelled,
            AcceptanceCohortInfrastructureReasonCodes.IoFailure,
            AcceptanceCohortInfrastructureReasonCodes.InvalidData
        ], classifications.Select(classification => classification.InfrastructureReasonCode));
        Assert.All(classifications, classification =>
        {
            Assert.Equal(AcceptanceCohortGateOutcome.InfrastructureFailure, classification.Outcome);
            Assert.True(AcceptanceCohortInfrastructureReasonCodes.IsSingleToken(classification.InfrastructureReasonCode));
            Assert.NotNull(classification.InfrastructureDetail);
            Assert.True(classification.InfrastructureDetail.Length <= 256);
            Assert.DoesNotContain('\n', classification.InfrastructureDetail);
        });
    }

    private static AcceptanceCohortMemberBinding Binding(
        string goalValue,
        char revisionCharacter,
        string path,
        string resource,
        ChangeRiskTier risk = ChangeRiskTier.Behavior,
        ConductorTransitionDecision promotion = ConductorTransitionDecision.Auto,
        string? mergeStatus = null,
        string? mergeReason = null) => new(
            new GoalId(goalValue),
            new string(revisionCharacter, 40),
            new string(revisionCharacter, 40),
            [path],
            [resource],
            risk,
            promotion,
            mergeStatus ?? GateReadyMergeStatus.Clean.ToString(),
            mergeReason ?? GateReadyMergeReason.NoConflictsDetected.ToString());
}

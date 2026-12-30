using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static AttributedFailureDeveloperRouteTests;
using static SoloAttributedFailureRouteFixture;
using static SoloRepairWorkflowTests;

public sealed class SoloRepairCheckAttemptTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly SpawnProcessIdentity Owner = new(1, DateTimeOffset.UnixEpoch, "test-child");

    [Fact]
    public void SoloRepairCheckLimit_DefaultsWhenOmittedAndRoundTripsExplicitOverride()
    {
        var json = JsonNode.Parse(ConductorAutonomyPolicy.Conservative.ToJson())!.AsObject();
        json.Remove("maxConcurrentSoloRepairChecks");
        var defaults = ConductorAutonomyPolicy.ParseJson(json.ToJsonString());
        Assert.Equal(Math.Min(DotnetBuildEnvironmentManager.BuildThrottleLimit,
            Math.Max(1, Environment.ProcessorCount / 4)), defaults.MaxConcurrentSoloRepairChecks);

        json["maxConcurrentSoloRepairChecks"] = 7;
        var policy = ConductorAutonomyPolicy.ParseJson(json.ToJsonString());
        Assert.Equal(7, policy.MaxConcurrentSoloRepairChecks);
        Assert.Equal(7, ConductorAutonomyPolicy.ParseJson(policy.ToJson()).MaxConcurrentSoloRepairChecks);

        var resolution = new ConductorPolicyResolution(policy, "conductor-policy.json", []);
        var reload = resolution.FormatReload(2, defaults);
        Assert.Contains($"oldMaxConcurrentSoloRepairChecks={defaults.MaxConcurrentSoloRepairChecks} ", reload, StringComparison.Ordinal);
        Assert.Contains("newMaxConcurrentSoloRepairChecks=7 ", reload, StringComparison.Ordinal);
        Assert.Contains("maxConcurrentSoloRepairChecks=7 ", ConductorPolicyResolution.FormatStartupPolicyValues(policy), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0", "must be greater than zero (got 0)")]
    [InlineData("-1", "must be greater than zero (got -1)")]
    [InlineData("null", "is required and must be an integer")]
    [InlineData("\"7\"", "is required and must be an integer")]
    [InlineData("1.5", "is required and must be an integer")]
    public void SoloRepairCheckLimit_RejectsInvalidPolicyValues(string value, string reason)
    {
        var json = JsonNode.Parse(ConductorAutonomyPolicy.Conservative.ToJson())!.AsObject();
        json["maxConcurrentSoloRepairChecks"] = JsonNode.Parse(value);

        var error = Assert.Throws<FormatException>(() => ConductorAutonomyPolicy.ParseJson(json.ToJsonString()));
        Assert.Contains($"maxConcurrentSoloRepairChecks {reason}", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(4, 1)]
    [InlineData(7, 1)]
    [InlineData(8, 2)]
    [InlineData(12, 3)]
    [InlineData(64, DotnetBuildEnvironmentManager.BuildThrottleLimit)]
    public void SoloRepairCheckLimit_DefaultUsesCoreCountAndBuildSlotCeiling(int logicalCores, int expected)
    {
        Assert.Equal(expected, ConductorAutonomyPolicy.DefaultMaxConcurrentSoloRepairChecks(logicalCores));
    }

    [Fact]
    public void ReadRepairAttribution_MovedPairHostBoundExactCandidatePass_IsTerminal()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        const string identity = "Mcg.AgentOrchestrator.Infrastructure.Tests.DisposableTrialRootNegativeControlTests." +
            "CloneSourceRepositoryWriteIsDeniedAndByteIdenticalAfterward";
        var finding = SoloRepairReplaySupport.Finding() with
        {
            Identity = identity,
            Check = "ProcessSpawningHostBound 1",
            BaselineCheck = "ProcessSpawningHostBound 1",
            Project = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj",
            Request = $"Mcg.AgentOrchestrator.Infrastructure.Tests: FullyQualifiedName~{identity}",
            CandidateArtifacts = []
        };
        var movedCandidate = new string('c', 40);
        var movedMain = new string('d', 40);
        var candidate = SoloRepairEvidenceTests.WritePassingArm(fixture.Root, finding, movedCandidate,
            FindingEvidenceArm.Candidate, identity);
        var baseline = SoloRepairEvidenceTests.WritePassingArm(fixture.Root, finding, movedMain,
            FindingEvidenceArm.Baseline, identity);
        var result = new FocusedEvidenceRunResult(finding.Request!, true, true, "focused test receipt",
            candidate.Checks, Arms: [candidate, baseline]);

        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result,
            movedCandidate, movedMain, finding, fixture.Root);

        Assert.Equal("passed", receipt.Outcome);
        Assert.Equal(SoloBaselineRepairStore.ExactIdentityPassed, receipt.Detail);
        Assert.True(receipt.LaneEnvironmentVerified);
        Assert.True(File.Exists(Assert.Single(receipt.CandidateArtifacts!).Path));

        var rejected = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result with
        {
            Arms = [candidate with { Accepted = false }, baseline]
        }, movedCandidate, movedMain, finding, fixture.Root);
        Assert.Equal("unresolved", rejected.Outcome);
        Assert.Contains("Candidate arm was not accepted", rejected.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("result", "the focused result was not accepted")]
    [InlineData("request", "the result request does not match the finding request")]
    [InlineData("count", "expected one Candidate arm, received 0")]
    [InlineData("revision", "the Candidate arm revision other does not match the requested revision")]
    [InlineData("accepted", "the Candidate arm was not accepted")]
    [InlineData("disposition", "the Candidate arm disposition does not match its pass status")]
    [InlineData("checks", "expected one executed check on the Candidate arm")]
    [InlineData("tools", "lane tool resolution was not recorded")]
    [InlineData("execution", "the check recorded no executed tests")]
    [InlineData("advisory", "the check was advisory")]
    [InlineData("reuse", "the check reused results from another attempt")]
    [InlineData("name", "check name other does not match")]
    [InlineData("artifacts", "the check returned no result artifacts")]
    [InlineData("multiple", "the focused result was not accepted")]
    public void ReadRepairCheck_InconclusiveSelection_NamesEachFailedCondition(string scenario, string reason)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var arm = SoloRepairEvidenceTests.WritePassingArm(fixture.Root, finding, finding.Candidate,
            FindingEvidenceArm.Candidate, finding.Identity);
        var check = Assert.Single(arm.Checks);
        check = scenario switch
        {
            "tools" => check with { LaneToolResolution = null },
            "execution" => check with { ExecutedTestCount = 0 },
            "advisory" => check with { Advisory = true },
            "reuse" => check with { TestResultIsExplicitCrossAttemptReuse = true },
            "name" => check with { Name = "other" },
            "artifacts" => check with { TestResultPaths = [] },
            _ => check
        };
        arm = arm with { Checks = [check] };
        var result = new FocusedEvidenceRunResult(finding.Request!, true, true, "focused test receipt", [check], Arms: [arm]);
        result = scenario switch
        {
            "result" => result with { Accepted = false },
            "request" => result with { Request = "other" },
            "count" => result with { Arms = [] },
            "revision" => result with { Arms = [arm with { Sha = "other" }] },
            "accepted" => result with { Arms = [arm with { Accepted = false }] },
            "disposition" => result with { Arms = [arm with { Disposition = FindingEvidenceArmDisposition.Red }] },
            "checks" => result with { Arms = [arm with { Checks = [] }] },
            "multiple" => result with { Accepted = false, Request = "other", Arms = [] },
            _ => result
        };

        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairCheck(result, FindingEvidenceArm.Candidate,
            finding.Candidate, finding, fixture.Root);

        Assert.Equal("unresolved", receipt.Outcome);
        if (scenario == "name") reason += " " + finding.BaselineCheck;
        Assert.StartsWith($"The verifier did not execute a conclusive selection on {finding.Candidate}: {reason}. Finding request: ",
            receipt.Detail);
    }

    [Theory]
    [InlineData(false, false, "inherited")]
    [InlineData(false, true, "passed")]
    [InlineData(true, false, "inherited")]
    [InlineData(true, true, "passed")]
    public void ReadRepairAttribution_CandidatePassOfOriginalIdentity_IsClassifiedByBaselineWhateverAllowCandidatePass(
        bool allowCandidatePass, bool baselinePassed, string expected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var (result, candidate, baseline) = AttributionArms(fixture.Root, finding, true, baselinePassed);

        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result,
            finding.Candidate, finding.Baseline, finding, fixture.Root, allowCandidatePass);

        Assert.Equal(expected, receipt.Outcome);
        Assert.Equal(baselinePassed ? "The original exact identity passed." : finding.BaselineCheck, receipt.Detail);
        Assert.True(receipt.LaneEnvironmentVerified);
        Assert.Equal(baseline.Sha256, Assert.Single(receipt.Artifacts).Sha256);
        Assert.Equal(candidate.Sha256, Assert.Single(receipt.CandidateArtifacts!).Sha256);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadRepairAttribution_CandidateOnlyTheoryRow_IsNotReproducedAtBaseline(bool unrelatedAmbiguity)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var result = CandidateOnlyTheoryRowAttribution(fixture.Root, finding, First + "(value: 2)", Long);
        if (unrelatedAmbiguity)
            AddAlternateBaselineTrxDefinition(result, Long);
        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result,
            finding.Candidate, finding.Baseline, finding, fixture.Root);

        Assert.Equal("passed", receipt.Outcome);
        Assert.Contains("was not reproduced", receipt.Detail, StringComparison.Ordinal);
        Assert.Contains(finding.Identity, receipt.Detail, StringComparison.Ordinal);
        Assert.Contains(finding.Baseline, receipt.Detail, StringComparison.Ordinal);
        Assert.True(receipt.LaneEnvironmentVerified);
        Assert.Equal(ArtifactDigest(FindingEvidenceArm.Baseline), Assert.Single(receipt.Artifacts).Sha256);
        Assert.Equal(ArtifactDigest(FindingEvidenceArm.Candidate), Assert.Single(receipt.CandidateArtifacts!).Sha256);

        string ArtifactDigest(FindingEvidenceArm kind) => SoloBaselineRepairStore.Digest(File.ReadAllBytes(
            Assert.Single(Assert.Single(result.Arms!, arm => arm.Arm == kind).Checks.Single().TestResultPaths!)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadRepairAttribution_ExactBaselinePassRejectsDuplicateDefinition(bool candidatePassed)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var candidateTrx = WriteArtifact(fixture.Root, "candidate.trx", candidatePassed, finding.Identity);
        var candidate = SoloRepairEvidenceTests.FocusedResult(finding, finding.Candidate, candidateTrx.Path,
            candidatePassed, true, finding.Identity);
        var baseline = SoloRepairEvidenceTests.WritePassingArm(fixture.Root, finding, finding.Baseline,
            FindingEvidenceArm.Baseline, Long, finding.Identity);
        var result = candidate with { Arms = [Assert.Single(candidate.Arms!), baseline] };
        AddAlternateBaselineTrxDefinition(result, Long);

        var error = Assert.Throws<InvalidDataException>(() => SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(
            result, finding.Candidate, finding.Baseline, finding, fixture.Root));

        Assert.StartsWith("solo-trx-ambiguous-definition", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("identity-failed", "inherited", null)]
    [InlineData("sibling-failed", "unresolved", "did not produce a unique executed row")]
    [InlineData("zero-executed", "unresolved", "the check recorded no executed tests")]
    [InlineData("other-revision", "unresolved", "does not match the requested revision")]
    [InlineData("ambiguous-identity", "unresolved", "did not produce a unique executed row")]
    [InlineData("alternate-definition-matches", "unresolved", "did not produce a unique executed row")]
    public void ReadRepairAttribution_CandidateOnlyTheoryRow_NegativeControlsKeepTodaysOutcome(
        string scenario, string expected, string? expectedDetail)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var result = scenario == "identity-failed"
            ? AttributionArms(fixture.Root, finding, candidatePassed: true, baselinePassed: false).Result
            : CandidateOnlyTheoryRowAttribution(fixture.Root, finding, scenario switch
            {
                "ambiguous-identity" => [finding.Identity, finding.Identity],
                "alternate-definition-matches" => [Long + "(value: 1)"],
                _ => [First + "(value: 2)"]
            });
        if (scenario == "alternate-definition-matches")
            AddAlternateBaselineTrxDefinition(result, First);
        var candidate = Assert.Single(result.Arms!, arm => arm.Arm == FindingEvidenceArm.Candidate);
        var baseline = Assert.Single(result.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
        var check = Assert.Single(baseline.Checks);
        switch (scenario)
        {
            case "sibling-failed":
                var failed = WriteArtifact(fixture.Root, "sibling.trx", false, Long);
                baseline = baseline with { Checks = [check with
                {
                    TestResultPaths = [.. check.TestResultPaths!, failed.Path],
                    ExecutedTestCount = 2,
                    FailingTestIdentities = [Long]
                }] };
                break;
            case "zero-executed":
                baseline = baseline with { Checks = [check with { ExecutedTestCount = 0 }] };
                break;
            case "other-revision":
                baseline = baseline with { Sha = new string('c', 40) };
                break;
        }

        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result with { Arms = [candidate, baseline] },
            finding.Candidate, finding.Baseline, finding, fixture.Root);

        Assert.Equal(expected, receipt.Outcome);
        if (expectedDetail is not null) Assert.Contains(expectedDetail, receipt.Detail, StringComparison.Ordinal);
        else Assert.Equal(finding.BaselineCheck, receipt.Detail);
        Assert.NotEmpty(receipt.CandidateArtifacts!);
        if (scenario == "alternate-definition-matches")
            Assert.Single(receipt.Artifacts);
    }

    [Fact]
    public void ReadRepairAttribution_QuotedTheoryRow_UnresolvedDetailsRecordArmEvidence()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        const string method = "Mcg.AgentOrchestrator.Infrastructure.Tests.SelectionComputationParityTests." +
            "RecordedGate_PreservesSelectionAndFallback";
        static string Row(string outcome) =>
            $"{method}(candidate: \"9ead607f...\", mainParent: \"97bae399...\", outcome: \"{outcome}\")";
        var finding = SoloRepairReplaySupport.Finding() with
        {
            Identity = Row("Resolved"),
            Request = $"Sample.Tests: FullyQualifiedName~{method}"
        };
        var result = CandidateOnlyTheoryRowAttribution(fixture.Root, finding, finding.Identity);
        var candidate = result.Arms![0];
        var baseline = result.Arms[1];
        var mismatch = candidate with { Disposition = FindingEvidenceArmDisposition.Red };
        var selection = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result with { Arms = [mismatch, baseline] },
            finding.Candidate, finding.Baseline, finding, fixture.Root);

        Assert.Equal("unresolved", selection.Outcome);
        Assert.StartsWith(SoloBaselineRepairStore.CandidateDidNotConfirm(finding.Candidate,
            "The verifier did not execute a conclusive selection on " + finding.Candidate), selection.Detail);
        Assert.Contains($"Finding request: {finding.Request}; result request: {result.Request}", selection.Detail, StringComparison.Ordinal);
        Assert.Contains("result accepted: True; Candidate arm count: 1.", selection.Detail, StringComparison.Ordinal);
        Assert.Contains($"Arm revision: {finding.Candidate}; accepted: True; passed: True; disposition: Red",
            selection.Detail, StringComparison.Ordinal);
        Assert.Contains($"checks: {finding.BaselineCheck} (executed tests: 1)", selection.Detail, StringComparison.Ordinal);

        string[] siblings = [Row("Inherited"), Row("Introduced"), Row("Unresolved")];
        var otherRows = SoloRepairEvidenceTests.WritePassingArm(fixture.Root, finding, finding.Candidate,
            FindingEvidenceArm.Candidate, siblings);
        var missing = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result with { Arms = [otherRows, baseline] },
            finding.Candidate, finding.Baseline, finding, fixture.Root);

        Assert.Equal("unresolved", missing.Outcome);
        Assert.StartsWith(SoloBaselineRepairStore.CandidateDidNotConfirm(finding.Candidate,
            "The verifier did not produce a unique executed row for the original identity."), missing.Detail);
        Assert.Contains($"Filter request: {result.Request}", missing.Detail, StringComparison.Ordinal);
        foreach (var sibling in siblings)
            Assert.Contains(sibling, missing.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadRepairAttribution_NonUniqueRows_ListsFirstTwentyAndCountsOmissions()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var rows = Enumerable.Range(2, 22).Select(value => $"{First}(value: {value})").ToArray();
        var result = CandidateOnlyTheoryRowAttribution(fixture.Root, finding, finding.Identity);
        var candidate = SoloRepairEvidenceTests.WritePassingArm(fixture.Root, finding, finding.Candidate,
            FindingEvidenceArm.Candidate, rows);
        var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result with { Arms = [candidate, result.Arms![1]] },
            finding.Candidate, finding.Baseline, finding, fixture.Root);

        Assert.Equal("unresolved", receipt.Outcome);
        Assert.EndsWith(string.Join(" | ", rows.Take(20)) + " (2 more omitted)", receipt.Detail);
    }

    [Fact]
    public void BatchedCheck_BaselineRanSelectorWithoutRow_ReturnsPassedReceipt()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (receipt, companionReceipt) = RunBatchedTheoryRowCheck(fixture, candidatePassed: true, ambiguousBaseline: false);
        var identity = First + "(value: 1)";

        Assert.Equal("passed", receipt.Outcome);
        Assert.Contains("was not reproduced", receipt.Detail, StringComparison.Ordinal);
        var baselineTrx = TrxContent(Assert.Single(receipt.Artifacts));
        Assert.DoesNotContain(identity, baselineTrx, StringComparison.Ordinal);
        Assert.Contains(First + "(value: 2)", baselineTrx, StringComparison.Ordinal);
        Assert.Contains(identity, TrxContent(Assert.Single(receipt.CandidateArtifacts!)), StringComparison.Ordinal);
        Assert.Equal("passed", companionReceipt?.Outcome);
    }

    [Theory]
    [InlineData(false, "failed")]
    [InlineData(true, "unresolved")]
    public void BatchedCheck_CandidateFailureRequiresUnambiguousBaseline(bool ambiguousBaseline, string expected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var (receipt, _) = RunBatchedTheoryRowCheck(fixture, candidatePassed: false, ambiguousBaseline: ambiguousBaseline);

        Assert.Equal(expected, receipt.Outcome);
        if (ambiguousBaseline)
            Assert.StartsWith("solo-trx-ambiguous-definition", receipt.Detail, StringComparison.Ordinal);
        else
            Assert.Contains(First + "(value: 1)", TrxContent(Assert.Single(receipt.Artifacts)), StringComparison.Ordinal);
    }

    private static (SoloRepairCheckReceipt Receipt, SoloRepairCheckReceipt? Companion) RunBatchedTheoryRowCheck(
        SoloAttributedFailureRouteFixture fixture, bool candidatePassed, bool ambiguousBaseline)
    {
        var workspace = Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var first = BatchRequest("theory", First + "(value: 1)");
        var companion = BatchRequest("companion", Long);
        var batch = Assert.Single(SoloRepairCheckBatch.Plan(fixture.Goal.Id.Value, [first, companion],
            sha => SoloRepairCheckBatch.ReadSettings(workspace, sha)));
        var launched = new List<(string Path, Guid Id)>();
        var coordinator = AttemptCoordinator(workspace, (path, id) =>
        {
            launched.Add((path, id));
            return Owner;
        });
        var verifier = new SoloRepairEvidenceTests.FocusedRepairVerifier((checkout, request, runBaseline) =>
        {
            Assert.True(runBaseline);
            Assert.Equal(batch.CombinedRequest, request);
            var candidateSha = GoalWorktrees.ResolveRequiredRef(checkout, "HEAD");
            Assert.Equal(first.CheckoutSha, candidateSha);
            var candidate = candidatePassed
                ? SoloRepairEvidenceTests.WritePassingArm(fixture.Root, first.Finding, candidateSha,
                    FindingEvidenceArm.Candidate, first.Finding.Identity, Long)
                : Assert.Single(SoloRepairEvidenceTests.FocusedResult(first.Finding, candidateSha,
                    WriteArtifact(fixture.Root, "candidate.trx", false, first.Finding.Identity).Path,
                    false, true, first.Finding.Identity).Arms!);
            var baseline = SoloRepairEvidenceTests.WritePassingArm(fixture.Root, first.Finding, first.BaselineSha,
                FindingEvidenceArm.Baseline, candidatePassed ? First + "(value: 2)" : Long + "(value: 1)", Long);
            var checkName = Assert.Single(candidate.Checks).Name;
            var coverage = new FocusedEvidenceCoverage(batch.Members.SelectMany(member => member.Targets)
                .Select(target => new FocusedEvidenceTargetCoverage(target, [checkName])).ToArray());
            var result = new FocusedEvidenceRunResult(request, true, candidatePassed, "focused batch", candidate.Checks,
                coverage, [candidate, baseline]);
            if (ambiguousBaseline)
                AddAlternateBaselineTrxDefinition(result, First);
            return result;
        });

        coordinator.StartOrObserve(store, batch, maxConcurrentChecks: 1);
        var (path, id) = Assert.Single(launched);
        var exitCode = SoloRepairCheckAttemptCoordinator.RunAttempt(path, id, attempt =>
            SoloRepairCheckAttemptCoordinator.ExecuteAttempt(workspace, store, verifier, (_, _) => Lease(workspace), attempt));

        Assert.True(exitCode == 0, File.ReadAllText(path));
        Assert.Equal(batch.CombinedRequest, Assert.Single(verifier.Requests));
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(first.Key, first.ProofIdentity));
        return (receipt, store.ReadVerifiedCheck(companion.Key, companion.ProofIdentity));

        SoloRepairCheckRequest BatchRequest(string key, string identity)
        {
            var (candidate, main) = (fixture.Context.CandidateSha, fixture.Context.MainSha);
            var selector = AcceptanceTrxTestIdentityResolver.NormalizeSelector(identity);
            var finding = SoloRepairReplaySupport.Finding() with
            {
                Candidate = candidate, Baseline = main, Main = main, Identity = identity,
                Request = $"{Project}: FullyQualifiedName~{selector}"
            };
            return new(key, finding, candidate, main, true, false,
                SoloBaselineRepairStore.FocusedProofIdentity(key, finding, candidate, main, true, false));
        }
    }

    [Theory]
    [InlineData(false, "inherited")]
    [InlineData(true, "introduced")]
    public void ReadRepairAttribution_CandidateFailure_KeepsInheritedOrIntroducedWhateverAllowCandidatePass(
        bool baselinePassed, string expected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var (result, candidate, baseline) = AttributionArms(fixture.Root, finding, false, baselinePassed);
        var baselineArm = SoloAcceptanceFailureReceiptReader.ReadRepairCheck(result, FindingEvidenceArm.Baseline,
            finding.Baseline, finding, fixture.Root);
        var candidateArm = SoloAcceptanceFailureReceiptReader.ReadRepairCheck(result, FindingEvidenceArm.Candidate,
            finding.Candidate, finding, fixture.Root);

        var allowed = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result,
            finding.Candidate, finding.Baseline, finding, fixture.Root, allowCandidatePass: true);
        var disallowed = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result,
            finding.Candidate, finding.Baseline, finding, fixture.Root, allowCandidatePass: false);

        Assert.Equal(expected, allowed.Outcome);
        Assert.Equal(expected, disallowed.Outcome);
        Assert.Equal(baselineArm.Detail, disallowed.Detail);
        Assert.Equal(baselineArm.LaneEnvironmentVerified, disallowed.LaneEnvironmentVerified);
        Assert.Equal(baseline.Sha256, Assert.Single(disallowed.Artifacts).Sha256);
        Assert.Equal(candidate.Sha256, Assert.Single(disallowed.CandidateArtifacts!).Sha256);
        Assert.Equal(Assert.Single(baselineArm.Artifacts), Assert.Single(disallowed.Artifacts));
        Assert.Equal(Assert.Single(candidateArm.Artifacts), Assert.Single(disallowed.CandidateArtifacts!));
        Assert.Equal(FailureMessage(candidateArm), FailureMessage(disallowed));
        Assert.Equal(allowed.Detail, disallowed.Detail);
        Assert.Equal(Assert.Single(allowed.Artifacts), Assert.Single(disallowed.Artifacts));
        Assert.Equal(Assert.Single(allowed.CandidateArtifacts!), Assert.Single(disallowed.CandidateArtifacts!));
        Assert.Equal(allowed.Feedback, disallowed.Feedback);
    }

    [Fact]
    public async Task DisallowedCandidatePassRequest_FocusedPass_EscalatesOnFirstTick()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = await RecordUnresolvedFailure(fixture);
        var goal = fixture.Goal;
        var (candidate, main) = (finding.Candidate, finding.Main);
        var workspace = Workspace(fixture);
        var store = Seed(workspace, goal, finding, repairId: null);
        var key = SoloBaselineRepairStore.PreviousAttributionKey(goal.Id.Value, finding, candidate, main);
        Assert.True(store.TryClaimCheck(key));
        Assert.Equal((key, false), store.ResolveAttributionRequest(goal.Id.Value, finding, candidate, main));
        var (coordinator, verifier) = PassingAttributionCoordinator(fixture, workspace, finding);
        Assert.True(coordinator.TryDeclineAdmission(goal, candidate, main, out _));

        var result = coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());

        AssertAttributionEscalated(result, goal, finding, key);
        Assert.Equal((finding.Request!, candidate), Assert.Single(verifier.FocusedRuns));
        var identity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, candidate, main, true, false);
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(key, identity));
        Assert.Equal("passed", receipt.Outcome);
        Assert.NotNull(receipt.Proof);
        Assert.NotEmpty(receipt.CandidateArtifacts!);
        Assert.True(coordinator.TryDeclineAdmission(goal, candidate, main, out var reason));
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, reason);
        var earlier = finding with { Candidate = main };
        Assert.False(store.IsEvidenceCurrent(goal.Id.Value, [earlier], candidate, main));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredUnresolvedCandidatePass_UnderDisallowedRequest_RerunsAttributionAndEscalates(bool staged)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = await RecordUnresolvedFailure(fixture);
        var goal = fixture.Goal;
        var (candidate, main) = (finding.Candidate, finding.Main);
        var workspace = Workspace(fixture);
        var store = Seed(workspace, goal, finding, repairId: null);
        var previousKey = SoloBaselineRepairStore.PreviousAttributionKey(goal.Id.Value, finding, candidate, main);
        var currentKey = SoloBaselineRepairStore.AttributionKey(goal.Id.Value, finding, candidate, main);
        var root = Directory.CreateDirectory(store.ResultDirectory(previousKey)).FullName;
        var baselineTrx = WriteArtifact(root, "baseline.trx", true, finding.Identity);
        var candidateTrx = WriteArtifact(root, "candidate.trx", true, finding.Identity);
        var identity = SoloBaselineRepairStore.FocusedProofIdentity(previousKey, finding, candidate, main, true, false);
        var detail = $"The candidate arm at {candidate} did not confirm the original exact failure: The original exact identity passed.";
        var legacy = new SoloRepairCheckReceipt("unresolved", detail, [baselineTrx], [candidateTrx]);
        var path = Path.Combine(root, "focused-result.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SoloRepairVerifierResult(identity, legacy, ProjectBound: true));
        File.WriteAllBytes(path, bytes);
        legacy = legacy with { Proof = new(path, SoloBaselineRepairStore.Digest(bytes)) };
        Assert.True(store.TryClaimCheck(previousKey));
        if (staged)
            store.RecordCheckExecution(previousKey, legacy);
        else
            store.CompleteCheck(previousKey, legacy);
        Assert.Equal("unresolved", SoloBaselineRepairStore.ReadVerifierResult(path, root, identity, legacy.Proof!.Sha256).Outcome);
        Assert.Null(store.ReadCheck(currentKey));
        Assert.Equal((currentKey, true), store.ResolveAttributionRequest(goal.Id.Value, finding, candidate, main));
        var (coordinator, verifier) = PassingAttributionCoordinator(fixture, workspace, finding);

        var result = coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());

        AssertAttributionEscalated(result, goal, finding, currentKey);
        Assert.Equal((finding.Request!, candidate), Assert.Single(verifier.FocusedRuns));
        Assert.Equal((currentKey, true), store.ResolveAttributionRequest(goal.Id.Value, finding, candidate, main));
        var currentIdentity = SoloBaselineRepairStore.FocusedProofIdentity(currentKey, finding, candidate, main, true, true);
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(currentKey, currentIdentity));
        Assert.Equal("passed", receipt.Outcome);
        Assert.NotNull(receipt.Proof);
        Assert.True(coordinator.TryDeclineAdmission(goal, candidate, main, out var reason));
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, reason);
        var retained = Assert.IsType<SoloRepairCheckReceipt>(staged
            ? store.ReadCheckExecution(previousKey)
            : store.ReadCheck(previousKey));
        Assert.Equal("unresolved", retained.Outcome);
        Assert.Equal(detail, retained.Detail);
        Assert.Equal(legacy.Proof, retained.Proof);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("inherited")]
    [InlineData("introduced")]
    [InlineData("passed")]
    [InlineData("failed")]
    public async Task Advance_WhileCheckIsBlockedHoldsOnce_ThenConsumesTheInlineEquivalent(string outcome)
    {
        var validation = outcome is "passed" or "failed";
        using var fixture = new SoloAttributedFailureRouteFixture();
        var goal = fixture.Kernel.GetGoal(fixture.Goal.Id);
        var unmodified = Goal.FromSnapshot(goal.ToSnapshot());
        await fixture.Produce(baselineFails: true, singleRow: true);
        if (!validation)
            fixture.ReplaceProof(proof => proof with { Checks = proof.Checks.Select(item => item with { Artifacts = [] }).ToArray() });
        var summary = fixture.Summary;
        fixture.Kernel.RecordAcceptanceFailure(goal.Id, summary.FailedChecks!, summary.BranchHeadSha, summary.MainHeadSha,
            summary.CheckAttributions, summary.BaselineAttestation, summary.AttemptId, summary.SoloFailureReceipt);
        var finding = Assert.Single(Assert.IsType<SoloRepairPartition>(
            SoloAcceptanceFailureReceiptReader.ReadRepairPartition(goal, fixture.Context, summary)).Findings);
        Assert.Equal(validation, finding.Inherited);

        var main = fixture.Context.MainSha;
        string? repairId = null;
        if (validation)
        {
            repairId = CompletedGoal(fixture.Kernel).Id.Value;
            fixture.Git("checkout", "main");
            fixture.Git("commit", "--allow-empty", "-m", $"Integrate goal/{repairId}: baseline repair");
            main = fixture.Git("rev-parse", "main");
        }
        var pair = new GateReadyCandidateRevisionPair(fixture.Context.CandidateSha, main);
        var workspace = Workspace(fixture);
        var store = Seed(workspace, unmodified, finding, repairId);
        var key = validation ? SoloBaselineRepairStore.ValidationKey(finding, main) :
            store.ResolveAttributionRequest(unmodified.Id.Value, finding, fixture.Context.CandidateSha, main).Key;

        var inlineWorkspace = OrchestratorWorkspace.ForProject(workspace.ProjectName, fixture.Repo, integrationBranch: "main",
            dataRootDirectory: Path.Combine(fixture.Root, "inline-data"));
        Directory.CreateDirectory(inlineWorkspace.OrchestratorDirectory);
        _ = StateDbMigrations.EnsureUpToDate(inlineWorkspace.SqliteStatePath);
        var inlineStore = Seed(inlineWorkspace, unmodified, finding, repairId);
        var inline = Coordinator(inlineWorkspace, NewVerifier((_, _, _) => CheckName()), (_, _) => Lease(inlineWorkspace));
        var expected = Observe(inline, unmodified);
        var expectedReceipt = Assert.IsType<SoloRepairCheckReceipt>(inlineStore.ReadCheck(key));
        Assert.Equal(outcome, expectedReceipt.Outcome);

        var enteredSlot = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifierThread = 0;
        var verifier = NewVerifier((_, _, _) =>
        {
            verifierThread = Environment.CurrentManagedThreadId;
            return CheckName();
        });
        var launches = 0;
        Task<int>? child = null;
        SoloRepairCheckRequest? observed = null;
        var attempts = AttemptCoordinator(workspace, (path, id) =>
        {
            launches++;
            child = Task.Factory.StartNew(() => SoloRepairCheckAttemptCoordinator.RunAttempt(path, id, attempt =>
            {
                observed = attempt.Request;
                return SoloRepairCheckRunner.Run(workspace, store, verifier, (_, _) =>
                {
                    enteredSlot.SetResult(Environment.CurrentManagedThreadId);
                    releaseSlot.Task.GetAwaiter().GetResult();
                    return Lease(workspace);
                }, attempt.Request);
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return Owner;
        });
        var background = Coordinator(workspace, verifier, (_, _) => throw new InvalidOperationException("Tick acquired the build slot."), attempts);
        Task<int> StartPendingTick() => Task.Factory.StartNew(() =>
        {
            var caller = Environment.CurrentManagedThreadId;
            AssertPending(background, unmodified, finding.Request!);
            return caller;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var tick = StartPendingTick();
        int tickThread;
        try
        {
            tickThread = await WaitForEventAsync(tick, "the first pending tick to return");
            var slotThread = await WaitForEventAsync(enteredSlot.Task, "the child to reach the build-slot gate");
            Assert.NotEqual(tickThread, slotThread);
            tick = StartPendingTick();
            await WaitForEventAsync(tick, "the second pending tick to return while the build-slot gate is closed");
            Assert.Equal(1, launches);
            Assert.Equal(1, attempts.CountLiveAttempts());
            Assert.Null(store.ReadCheck(key));
        }
        finally
        {
            releaseSlot.TrySetResult();
            if (!tick.IsCompleted)
            {
                // Join a timed-out tick after unblocking it, preserving the original failure.
                await WaitForEventAsync(Task.WhenAny(tick), "the pending tick to finish after the build-slot gate opens");
            }
            if (child is not null)
                Assert.Equal(0, await WaitForEventAsync(child, "the child attempt to exit after the build-slot gate opens"));
        }

        Assert.NotEqual(0, verifierThread);
        Assert.NotEqual(tickThread, verifierThread);
        Assert.Equal(key, observed?.Key);
        Assert.Equal(!validation, observed?.RunBaseline);
        Assert.Equal(expected, Observe(background, unmodified));
        var actual = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(key, observed!.ProofIdentity));
        Assert.Equal(expectedReceipt.Outcome, actual.Outcome);
        Assert.Equal(expectedReceipt.Detail, actual.Detail);
        Assert.Equal(expectedReceipt.LaneEnvironmentVerified, actual.LaneEnvironmentVerified);
        Assert.Equal(expectedReceipt.Artifacts.Select(TrxContent), actual.Artifacts.Select(TrxContent));
        Assert.Equal(expectedReceipt.CandidateArtifacts?.Select(TrxContent), actual.CandidateArtifacts?.Select(TrxContent));
        if (outcome == "passed")
        {
            Assert.Null(expectedReceipt.Feedback);
            Assert.Null(actual.Feedback);
        }
        else
        {
            Assert.Equal(FailureMessage(expectedReceipt), FailureMessage(actual));
        }
        Assert.NotNull(actual.Proof);
        Assert.Equal(1, launches);
        Assert.Single(verifier.FocusedRuns);
        Assert.Equal(0, attempts.CountLiveAttempts());

        string CheckName() => finding.BaselineCheck ?? finding.Check;

        ControlledVerifier NewVerifier(Func<string, string, bool, string>? selection = null) => new(fixture.Root)
        {
            Finding = finding, AttributionBaselinePass = outcome == "introduced", RefreshedBaselinePass = outcome == "passed",
            FocusedSelection = selection
        };

        SoloBaselineRepairCoordinator Coordinator(OrchestratorWorkspace state, ControlledVerifier runner,
            Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquire, SoloRepairCheckAttemptCoordinator? owned = null) =>
            new(state, fixture.Kernel, runner, _ => pair, _ => null,
                () => throw new RouteObservedException(), _ => new(true, false, false, false, false, false),
                (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks, acquire, checkAttempts: owned);
    }

    [Fact]
    public void Admission_DefersExcessRequestsAndRefillsSlots()
    {
        const int bound = 3;
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var storePath = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(storePath);
        var requests = Enumerable.Range(0, 24).Select(index => CheckRequest(fixture, $"check-{index}")).ToArray();
        var launched = new List<(string Path, Guid Id)>();
        var completed = 0;
        var peakLive = 0;
        var coordinator = AttemptCoordinator(workspace, (path, id) =>
        {
            launched.Add((path, id));
            peakLive = Math.Max(peakLive, launched.Count - completed);
            return Owner with { ProcessId = launched.Count };
        });

        for (var index = 0; index < requests.Length; index++)
        {
            coordinator.StartOrObserve(store, requests[index], bound);
            Assert.Equal(Math.Min(index + 1, bound), coordinator.CountLiveAttempts());
        }
        Assert.Equal(bound, launched.Count);
        foreach (var request in requests.Skip(bound))
        {
            var attemptDirectory = Path.Combine(workspace.OrchestratorDirectory, "solo-repair-check-attempts",
                SoloBaselineRepairStore.Key(workspace.SqliteStatePath, request.Key));
            Assert.False(Directory.Exists(attemptDirectory), $"Unexpected attempt directory for {request.Key}.");
        }
        Assert.Equal(0, SoloRepairReplaySupport.Count(storePath, "solo_repair_check"));
        Assert.Equal(0, SoloRepairReplaySupport.Count(storePath, "solo_repair_check_execution"));

        foreach (var request in requests.Skip(bound))
        {
            var (path, id) = launched[completed++];
            Assert.Equal(0, SoloRepairCheckAttemptCoordinator.RunAttempt(path, id, _ => new("passed", "", [])));
            Assert.Equal(bound - 1, coordinator.CountLiveAttempts());

            coordinator.StartOrObserve(store, request, bound);
            Assert.Equal(bound, coordinator.CountLiveAttempts());
        }
        Assert.Equal(requests.Length, launched.Count);
        Assert.Equal(requests.Length, launched.Select(attempt => attempt.Path).Distinct().Count());
        Assert.Equal(bound, peakLive);
    }

    [Fact]
    public void ReservedSlot_SeniorRequestLaunchesWhenSharedSlotsAreFull()
    {
        const int bound = 2;
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var progress = new List<string>();
        var launches = 0;
        var coordinator = new SoloRepairCheckAttemptCoordinator(workspace,
            new(Path.Combine(workspace.OrchestratorDirectory, "build")),
            launch: (_, _) =>
            {
                launches++;
                return new(Owner.ProcessId, Owner);
            },
            classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch,
            progress: progress.Add);
        var senior = fixture.Goal.Id;
        var seniority = new SoloRepairBypassSeniority();
        for (var index = 0; index < bound; index++)
        {
            var other = new GoalId(Guid.NewGuid().ToString("N"));
            coordinator.StartOrObserve(store, CheckRequest(fixture, other.Value), bound, other, seniority);
        }
        Assert.Equal(bound, coordinator.CountLiveAttempts());
        Assert.Empty(progress);

        seniority.RecordRepairPendingOldest(senior);
        seniority.RecordAdmission(new GoalId(Guid.NewGuid().ToString("N")), senior, 1, []);
        var request = CheckRequest(fixture, $"{senior.Value}-first");
        coordinator.StartOrObserve(store, request, bound, senior, seniority);
        Assert.Equal(bound + 1, launches);
        Assert.Equal(bound + 1, coordinator.CountLiveAttempts());
        Assert.Equal($"REPAIR_CHECK result=launched reason=solo-repair-seniority-reserved-slot goal={senior.Value[..8]} live={bound + 1} limit={bound}",
            Assert.Single(progress));

        coordinator.StartOrObserve(store, request, bound, senior, seniority);
        coordinator.StartOrObserve(store, CheckRequest(fixture, $"{senior.Value}-second"), bound, senior, seniority);
        Assert.Equal(bound + 1, launches);
        Assert.Equal(bound + 1, coordinator.CountLiveAttempts());
        Assert.Single(progress);
    }

    [Fact]
    public void ReservedSlot_RefusesNonSeniorAndFormerSeniorRequests()
    {
        const int bound = 1;
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var launches = 0;
        var coordinator = AttemptCoordinator(workspace, (_, _) =>
        {
            launches++;
            return Owner;
        });
        var senior = new GoalId("01234567aaaaaaaaaaaaaaaaaaaaaaaa");
        var other = new GoalId("01234567bbbbbbbbbbbbbbbbbbbbbbbb");
        var seniority = new SoloRepairBypassSeniority();
        seniority.RecordRepairPendingOldest(senior);
        seniority.RecordAdmission(other, senior, 1, []);
        coordinator.StartOrObserve(store, CheckRequest(fixture, other.Value), bound, other, seniority);
        Assert.Equal(bound, coordinator.CountLiveAttempts());

        coordinator.StartOrObserve(store, CheckRequest(fixture, $"{other.Value}-waiting"), bound, other, seniority);
        Assert.Equal(bound, launches);
        Assert.Equal(bound, coordinator.CountLiveAttempts());

        seniority.BeginTick([], 2, []);
        Assert.Null(seniority.GoalId);
        var request = CheckRequest(fixture, senior.Value);
        coordinator.StartOrObserve(store, request, bound, senior, seniority);
        Assert.Equal(bound, launches);
        Assert.Equal(bound, coordinator.CountLiveAttempts());

        seniority.RecordRepairPendingOldest(senior);
        seniority.RecordAdmission(other, senior, 2, []);
        coordinator.StartOrObserve(store, request, bound, senior, seniority);
        Assert.Equal(bound + 1, launches);
        Assert.Equal(bound + 1, coordinator.CountLiveAttempts());
    }

    [Fact]
    public async Task Admission_SerializesLastSlotAcrossCoordinatorInstances()
    {
        const int bound = 2;
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var existing = AttemptCoordinator(workspace, (_, _) => Owner);
        existing.StartOrObserve(store, CheckRequest(fixture, "existing"), bound);
        Assert.Equal(1, existing.CountLiveAttempts());

        var counting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstLaunches = 0;
        var first = AttemptCoordinator(workspace, (_, _) =>
        {
            firstLaunches++;
            return Owner with { ProcessId = 2 };
        }, owner =>
        {
            // Pause in the count before the first caller writes metadata for its new attempt.
            if (owner == Owner)
            {
                counting.TrySetResult();
                WaitForEventAsync(releaseCount.Task, "the first caller to be released from the capacity count")
                    .GetAwaiter().GetResult();
            }
            return SpawnTrackedProcessStatus.LiveMatch;
        });
        var competingLaunches = 0;
        var competitor = AttemptCoordinator(workspace, (_, _) =>
        {
            competingLaunches++;
            return Owner with { ProcessId = 3 };
        });

        var firstRequest = CheckRequest(fixture, "first");
        var competingRequest = CheckRequest(fixture, "competing");
        var firstAdmission = Task.Run(() => first.StartOrObserve(store, firstRequest, bound));
        var competingAdmission = Task.CompletedTask;
        try
        {
            await WaitForEventAsync(counting.Task, "the first caller to reach the capacity count");
            competingAdmission = Task.Run(() => competitor.StartOrObserve(store, competingRequest, bound));
            await WaitForEventAsync(competingAdmission, "the competing admission to return while the first caller is counting");
            Assert.Equal(0, competingLaunches);
        }
        finally
        {
            releaseCount.TrySetResult();
            await WaitForEventAsync(Task.WhenAll(firstAdmission, competingAdmission), "both admission calls to exit");
        }

        Assert.Equal(1, firstLaunches);
        Assert.Equal(bound, existing.CountLiveAttempts());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Admission_CountsChildBeforeItPublishesIdentity(bool childClaimsAttempt)
    {
        const int bound = 1;
        const int startingPid = 42;
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var storageRoot = new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build"));
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var firstRequest = CheckRequest(fixture, "starting");
        var waitingRequest = CheckRequest(fixture, "waiting");
        var launched = new List<(string Path, Guid Id)>();
        var startingProcessAbsent = false;

        SoloRepairCheckLaunch Launch(string path, Guid id)
        {
            launched.Add((path, id));
            return launched.Count == 1 ? new(startingPid, null) : new(Owner.ProcessId, Owner);
        }

        bool IsProcessAbsent(int pid)
        {
            Assert.Equal(startingPid, pid);
            return startingProcessAbsent;
        }

        var first = new SoloRepairCheckAttemptCoordinator(workspace, storageRoot, Launch,
            _ => SpawnTrackedProcessStatus.LiveMatch, IsProcessAbsent);
        first.StartOrObserve(store, firstRequest, bound);
        var (path, id) = Assert.Single(launched);

        // The fake child stays before writer acquisition until the test invokes RunAttempt.
        var contender = new SoloRepairCheckAttemptCoordinator(workspace, storageRoot, Launch,
            _ => SpawnTrackedProcessStatus.LiveMatch, IsProcessAbsent);
        Assert.Equal(1, contender.CountLiveAttempts());
        contender.StartOrObserve(store, firstRequest, bound);
        contender.StartOrObserve(store, waitingRequest, bound);
        Assert.Single(launched);
        var waitingDirectory = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!,
            SoloBaselineRepairStore.Key(workspace.SqliteStatePath, waitingRequest.Key));
        Assert.False(Directory.Exists(waitingDirectory));

        if (childClaimsAttempt)
        {
            Assert.Equal(0, SoloRepairCheckAttemptCoordinator.RunAttempt(path, id,
                _ => new("passed", "", []), Owner with { ProcessId = startingPid }));
        }
        else
        {
            startingProcessAbsent = true;
        }
        Assert.Equal(0, contender.CountLiveAttempts());
        contender.StartOrObserve(store, waitingRequest, bound);
        Assert.Equal(2, launched.Count);
        Assert.Equal(waitingDirectory, Path.GetDirectoryName(launched[1].Path));
        Assert.Equal(1, contender.CountLiveAttempts());
    }

    [Fact]
    public void Admission_ReleasesStartingSlotAfterOriginalProcessExitsAndPidIsReused()
    {
        const int bound = 1;
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var storageRoot = new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build"));
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var firstRequest = CheckRequest(fixture, "starting");
        var waitingRequest = CheckRequest(fixture, "waiting");
        var processAtStartingPid = Owner with { ProcessId = 42 };
        var launched = new List<string>();
        Action? originalProcessExited = null;

        SoloRepairCheckLaunch Launch(string path, Guid _)
        {
            launched.Add(path);
            return launched.Count == 1
                ? new(processAtStartingPid.ProcessId, null, onExit => originalProcessExited = onExit)
                : new(Owner.ProcessId, Owner);
        }

        bool IsProcessAbsent(int pid) => pid != processAtStartingPid.ProcessId;

        var coordinator = new SoloRepairCheckAttemptCoordinator(workspace, storageRoot, Launch,
            _ => SpawnTrackedProcessStatus.LiveMatch, IsProcessAbsent);
        coordinator.StartOrObserve(store, firstRequest, bound);
        coordinator.StartOrObserve(store, waitingRequest, bound);
        Assert.Single(launched);
        Assert.Equal(1, coordinator.CountLiveAttempts());
        Assert.NotNull(originalProcessExited);

        // By the next observation, the child exited without publishing an outcome and the PID was reused.
        processAtStartingPid = processAtStartingPid with { StartedAt = processAtStartingPid.StartedAt.AddSeconds(1) };
        originalProcessExited();

        var restarted = new SoloRepairCheckAttemptCoordinator(workspace, storageRoot, Launch,
            _ => SpawnTrackedProcessStatus.LiveMatch, IsProcessAbsent);
        Assert.Equal(0, restarted.CountLiveAttempts());
        restarted.StartOrObserve(store, waitingRequest, bound);
        Assert.Equal(2, launched.Count);
        Assert.Equal(SoloBaselineRepairStore.Key(workspace.SqliteStatePath, waitingRequest.Key),
            Path.GetFileName(Path.GetDirectoryName(launched[1])));
        Assert.Equal(1, restarted.CountLiveAttempts());
    }

    [Fact]
    public void FailedExecution_SurfacesRecordedDetailForSameProofAfterRestart()
    {
        const string failure = "Timed out preparing the focused check worktree.";
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var candidate = fixture.Context.CandidateSha;
        var main = fixture.Context.MainSha;
        var finding = SoloRepairReplaySupport.Finding() with { Candidate = candidate, Main = main, Baseline = main };
        var (key, allowCandidatePass) = store.ResolveAttributionRequest(fixture.Goal.Id.Value, finding, candidate, main);
        var request = new SoloRepairCheckRequest(key, finding, candidate, main, true, allowCandidatePass,
            SoloBaselineRepairStore.FocusedProofIdentity(key, finding, candidate, main, true, allowCandidatePass));
        var launched = new List<(string Path, Guid Id)>();
        SpawnProcessIdentity Launch(string path, Guid id)
        {
            launched.Add((path, id));
            return Owner;
        }

        var coordinator = AttemptCoordinator(workspace, Launch);
        coordinator.StartOrObserve(store, request, maxConcurrentChecks: 1);
        var first = Assert.Single(launched);
        Assert.Equal(1, SoloRepairCheckAttemptCoordinator.RunAttempt(first.Path, first.Id,
            _ => throw new TimeoutException(failure)));

        var error = Assert.Throws<InvalidOperationException>(() => coordinator.StartOrObserve(store, request, maxConcurrentChecks: 1));
        Assert.Contains(failure, error.Message, StringComparison.Ordinal);
        var restarted = AttemptCoordinator(workspace, Launch);
        var recoveredError = Assert.Throws<InvalidOperationException>(() => restarted.StartOrObserve(store, request, maxConcurrentChecks: 1));
        Assert.Equal(error.Message, recoveredError.Message);
        Assert.Single(launched);
        Assert.Null(store.ReadCheck(key));

        var changedProof = request with
        {
            AllowCandidatePass = !allowCandidatePass,
            ProofIdentity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, candidate, main, true, !allowCandidatePass)
        };
        restarted.StartOrObserve(store, changedProof, maxConcurrentChecks: 1);
        Assert.Equal(2, launched.Count);
    }

    [Fact]
    public void FailedExecution_RecoversStagedResultAfterRestartWithoutRerunningVerifier()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var storePath = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(storePath);
        var main = fixture.Context.MainSha;
        var finding = SoloRepairReplaySupport.Finding() with { Baseline = main };
        var key = SoloBaselineRepairStore.ValidationKey(finding, main);
        var request = new SoloRepairCheckRequest(key, finding, main, main, false, false,
            SoloBaselineRepairStore.FocusedProofIdentity(key, finding, main, main, false, false));
        var launched = new List<(string Path, Guid Id)>();
        SpawnProcessIdentity Launch(string path, Guid id)
        {
            launched.Add((path, id));
            return Owner;
        }

        var verifier = new ControlledVerifier(fixture.Root) { Finding = finding };
        SoloRepairReplaySupport.ExecuteSql(storePath, """
            CREATE TRIGGER stop_check_ack BEFORE UPDATE OF result ON solo_repair_check
            BEGIN SELECT RAISE(ABORT, 'lost check write'); END
            """);
        AttemptCoordinator(workspace, Launch).StartOrObserve(store, request, maxConcurrentChecks: 1);
        var first = Assert.Single(launched);
        Assert.Equal(1, SoloRepairCheckAttemptCoordinator.RunAttempt(first.Path, first.Id, attempt =>
            SoloRepairCheckRunner.Run(workspace, store, verifier, (_, _) => Lease(workspace), attempt.Request)));
        var staged = Assert.IsType<SoloRepairCheckReceipt>(store.ReadCheckExecution(key));
        Assert.Equal("passed", staged.Outcome);
        Assert.NotNull(staged.Proof);
        Assert.Null(store.ReadCheck(key));
        Assert.Equal((finding.Request!, main), Assert.Single(verifier.FocusedRuns));
        SoloRepairReplaySupport.ExecuteSql(storePath, "DROP TRIGGER stop_check_ack");

        var restarted = AttemptCoordinator(workspace, Launch);
        restarted.StartOrObserve(store, request, maxConcurrentChecks: 1);
        Assert.Equal(2, launched.Count);
        var recovery = launched[1];
        Assert.NotEqual(first.Id, recovery.Id);
        Assert.Equal(0, SoloRepairCheckAttemptCoordinator.RunAttempt(recovery.Path, recovery.Id, attempt =>
            SoloRepairCheckRunner.Run(workspace, store, verifier,
                (_, _) => throw new InvalidOperationException("Recovery must consume staged proof before acquiring a slot."),
                attempt.Request)));
        var completed = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(key, request.ProofIdentity));
        Assert.Equal(staged.Outcome, completed.Outcome);
        Assert.Equal(staged.Proof, completed.Proof);
        Assert.Null(store.ReadCheckExecution(key));
        Assert.Single(verifier.FocusedRuns);
    }

    [Fact]
    public async Task Restart_ObservesLiveOwnerAndHeldMutex_ThenCompletesStagedCheckWithoutExecuting()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var main = fixture.Context.MainSha;
        var finding = SoloRepairReplaySupport.Finding() with { Baseline = main };
        var key = SoloBaselineRepairStore.ValidationKey(finding, main);
        var request = new SoloRepairCheckRequest(key, finding, main, main, false, false,
            SoloBaselineRepairStore.FocusedProofIdentity(key, finding, main, main, false, false));
        var launched = new List<(string Path, Guid Id)>();
        SpawnProcessIdentity Launch(string path, Guid id)
        {
            launched.Add((path, id));
            return Owner;
        }

        AttemptCoordinator(workspace, Launch).StartOrObserve(store, request, maxConcurrentChecks: 1);
        var first = Assert.Single(launched);
        AttemptCoordinator(workspace, Launch).StartOrObserve(store, request, maxConcurrentChecks: 1);
        Assert.Single(launched);

        var staged = RecordPassedValidation(store, finding, main);
        SoloRepairReplaySupport.ExecuteSql(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName),
            "UPDATE solo_repair_check SET result = NULL");
        store.RecordCheckExecution(key, staged);
        var recovered = AttemptCoordinator(workspace, Launch, _ => SpawnTrackedProcessStatus.DeadOrRecycled);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var legacy = Task.Factory.StartNew(() =>
        {
            using var mutex = SoloRepairCheckRunner.OpenOwnership(workspace.SqliteStatePath, key);
            Assert.True(SoloRepairCheckRunner.TryTakeOwnership(mutex));
            try
            {
                held.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
            finally { mutex.ReleaseMutex(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await WaitForEventAsync(held.Task, "the prior execution to acquire the check mutex");
            recovered.StartOrObserve(store, request, maxConcurrentChecks: 1);
            Assert.Single(launched);
            Assert.Null(store.ReadCheck(key));
        }
        finally
        {
            release.TrySetResult();
            await WaitForEventAsync(legacy, "the prior execution to release the check mutex and exit");
        }

        recovered.StartOrObserve(store, request, maxConcurrentChecks: 1);
        Assert.Equal(2, launched.Count);
        var second = launched[1];
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(0, SoloRepairCheckAttemptCoordinator.RunAttempt(first.Path, first.Id,
            _ => throw new InvalidOperationException("A superseded child must not execute.")));
        var verifier = new ControlledVerifier(fixture.Root);
        Assert.Equal(0, SoloRepairCheckAttemptCoordinator.RunAttempt(second.Path, second.Id, attempt =>
            SoloRepairCheckRunner.Run(workspace, store, verifier,
                (_, _) => throw new InvalidOperationException("Recovery must consume staged proof before acquiring a slot."),
                attempt.Request)));
        Assert.Equal(staged.Proof, store.ReadVerifiedCheck(key, request.ProofIdentity)?.Proof);
        Assert.Null(store.ReadCheckExecution(key));
        Assert.Empty(verifier.FocusedRuns);
    }

    private static FocusedEvidenceRunResult CandidateOnlyTheoryRowAttribution(string root, SoloRepairFinding finding,
        params string[] baselineRows)
    {
        var candidate = SoloRepairEvidenceTests.WritePassingArm(root, finding, finding.Candidate,
            FindingEvidenceArm.Candidate, finding.Identity);
        var baseline = SoloRepairEvidenceTests.WritePassingArm(root, finding, finding.Baseline,
            FindingEvidenceArm.Baseline, baselineRows);
        return new(finding.Request!, true, true, "focused test receipt", candidate.Checks, Arms: [candidate, baseline]);
    }

    private static void AddAlternateBaselineTrxDefinition(FocusedEvidenceRunResult result, string qualifiedMethod)
    {
        var baseline = Assert.Single(result.Arms!, arm => arm.Arm == FindingEvidenceArm.Baseline);
        var path = Assert.Single(Assert.Single(baseline.Checks).TestResultPaths!);
        var trx = XDocument.Load(path);
        var primary = trx.Descendants("UnitTest").First();
        var separator = qualifiedMethod.LastIndexOf('.');
        primary.AddAfterSelf(new XElement("UnitTest", new XAttribute(primary.Attribute("id")!),
            new XElement("TestMethod", new XAttribute("className", qualifiedMethod[..separator]),
                new XAttribute("name", qualifiedMethod[(separator + 1)..]))));
        trx.Save(path);
    }

    private static (FocusedEvidenceRunResult Result, SoloAcceptanceArtifact Candidate, SoloAcceptanceArtifact Baseline)
        AttributionArms(string root, SoloRepairFinding finding, bool candidatePassed, bool baselinePassed)
    {
        var candidateTrx = WriteArtifact(root, "candidate.trx", candidatePassed, finding.Identity);
        var baselineTrx = WriteArtifact(root, "baseline.trx", baselinePassed, finding.Identity);
        var candidate = SoloRepairEvidenceTests.FocusedResult(finding, finding.Candidate, candidateTrx.Path,
            candidatePassed, true, finding.Identity);
        var baseline = SoloRepairEvidenceTests.FocusedResult(finding, finding.Baseline, baselineTrx.Path,
            baselinePassed, true, finding.Identity, FindingEvidenceArm.Baseline);
        return (candidate with { Arms = [Assert.Single(candidate.Arms!), Assert.Single(baseline.Arms!)] },
            candidateTrx, baselineTrx);
    }

    private static SoloAcceptanceArtifact WriteArtifact(string root, string name, bool passed, string identity)
    {
        var path = Path.Combine(root, name);
        WriteTrx(path, passed, identity);
        return new(path, SoloBaselineRepairStore.Digest(File.ReadAllBytes(path)));
    }

    private static async Task<SoloRepairFinding> RecordUnresolvedFailure(SoloAttributedFailureRouteFixture fixture)
    {
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.ReplaceProof(proof => proof with { Checks = proof.Checks.Select(item => item with { Artifacts = [] }).ToArray() });
        fixture.Record(fixture.Summary);
        Assert.Equal(GoalStatus.AcceptanceFailed, fixture.Goal.Status);
        var finding = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        Assert.False(finding.Inherited);
        Assert.NotNull(finding.Request);
        return finding;
    }

    private static (SoloBaselineRepairCoordinator Coordinator, ControlledVerifier Verifier) PassingAttributionCoordinator(
        SoloAttributedFailureRouteFixture fixture, OrchestratorWorkspace workspace, SoloRepairFinding finding)
    {
        var verifier = new ControlledVerifier(fixture.Root)
        {
            Finding = finding, AttributionCandidatePass = true, AttributionBaselinePass = true
        };
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(finding.Candidate, finding.Main), _ => fixture.Context,
            () => throw new RouteObservedException(), _ => new(true, false, false, false, false, false),
            (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks, (_, _) => Lease(workspace),
            readRecheckScope: (_, _, _) => new(true, ["tests/Sample.Tests/SoloTests.cs"],
                ReverseDependencyTestSelection.Resolved(["SoloTests"]), new Dictionary<string, IReadOnlyList<string>>
                {
                    ["Sample.Tests.SoloTests"] = ["tests/Sample.Tests/SoloTests.cs"]
                }) { Reason = "resolved" });
        return (coordinator, verifier);
    }

    private static void AssertAttributionEscalated(ConductorAdvanceResult? result, Goal goal, SoloRepairFinding finding, string key)
    {
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, held.Decision?.DiscriminatingEvidence);
        Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
        Assert.False(SoloFreshGateAdmission.WasAdmitted(goal, SoloHoldReasons.RepairValidated, finding.Candidate, finding.Main));
        Assert.Contains("FocusedPassedOnUnmovedPair", held.Reason);
        Assert.Contains(key, held.Reason);
    }

    private static async Task WaitForEventAsync(Task completion, string eventDescription)
    {
        try
        {
            await completion.WaitAsync(HangGuard);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"Timed out waiting for {eventDescription}.", exception);
        }
    }

    private static async Task<T> WaitForEventAsync<T>(Task<T> completion, string eventDescription)
    {
        await WaitForEventAsync((Task)completion, eventDescription);
        return await completion;
    }

    private static SoloRepairCheckAttemptCoordinator AttemptCoordinator(OrchestratorWorkspace workspace,
        Func<string, Guid, SpawnProcessIdentity> launch, Func<SpawnProcessIdentity, SpawnTrackedProcessStatus>? classify = null) =>
        new(workspace, new DotnetBuildStorageRoot(Path.Combine(workspace.OrchestratorDirectory, "build")),
            launch, classify ?? (_ => SpawnTrackedProcessStatus.LiveMatch));

    private static SoloRepairCheckRequest CheckRequest(SoloAttributedFailureRouteFixture fixture, string key)
    {
        var main = fixture.Context.MainSha;
        var finding = SoloRepairReplaySupport.Finding() with { Baseline = main };
        return new(key, finding, main, main, false, false,
            SoloBaselineRepairStore.FocusedProofIdentity(key, finding, main, main, false, false));
    }

    private static SoloBaselineRepairStore Seed(OrchestratorWorkspace workspace, Goal goal, SoloRepairFinding finding, string? repairId)
    {
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(goal.Id.Value, [finding]);
        if (repairId is not null)
        {
            store.ReserveGroup(finding.GroupKey, "{}");
            store.AcknowledgeRepair(finding.GroupKey, repairId);
        }
        return store;
    }

    private static DotnetBuildEnvironmentLease Lease(OrchestratorWorkspace workspace) =>
        AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory);

    private static string TrxContent(SoloAcceptanceArtifact artifact)
    {
        var root = XElement.Load(artifact.Path);
        root.Attribute("id")?.Remove();
        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static string FailureMessage(SoloRepairCheckReceipt receipt)
    {
        var feedback = Assert.IsType<string>(receipt.Feedback);
        var failureArtifact = Assert.Single(receipt.CandidateArtifacts ?? receipt.Artifacts);
        var artifactReference = $" (trx: {failureArtifact.Path})";
        Assert.EndsWith(artifactReference, feedback, StringComparison.Ordinal);
        return feedback[..^artifactReference.Length];
    }

    private static ConductorAdvanceResult? Advance(SoloBaselineRepairCoordinator coordinator, Goal goal) =>
        coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);

    private static void AssertPending(SoloBaselineRepairCoordinator coordinator, Goal goal, string request)
    {
        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(Advance(coordinator, goal)?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairPending, outcome.Decision?.DiscriminatingEvidence);
        Assert.Contains(request, outcome.Reason, StringComparison.Ordinal);
    }

    private static (string? Reason, string? Detail) Observe(SoloBaselineRepairCoordinator coordinator, Goal goal)
    {
        try
        {
            var outcome = Advance(coordinator, goal)?.Outcome;
            if (outcome is null) return (null, null);
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(outcome);
            return (held.Decision?.DiscriminatingEvidence, held.Reason);
        }
        catch (RouteObservedException)
        {
            return ("route to Developer", null);
        }
    }

    private sealed class RouteObservedException : Exception;
}

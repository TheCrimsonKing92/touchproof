using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SoloRepairLinkedGateProofTests
{
    [Theory]
    [InlineData("final", false)]
    [InlineData("temporary", false)]
    [InlineData("final", true)]
    [InlineData("temporary", true)]
    public void Linked_gate_proof_is_authenticated_on_ordinary_reads_and_recovery(string envelopeLocation, bool tamper)
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Assert.NotNull(request.LinkedBaseline);
        var result = scenario.Run(request);
        Assert.Equal("introduced", result.Outcome);
        Assert.Equal([FindingEvidenceArm.Candidate], scenario.Verifier.Arms);
        Assert.StartsWith(new string('x', 1997) + "...", result.Feedback!);
        Assert.Equal(scenario.GateArtifact, Assert.Single(result.Artifacts));
        var envelope = scenario.ReadEnvelope();
        var link = Assert.IsType<SoloRepairLinkedBaseline>(envelope.LinkedBaseline);
        Assert.Equal(scenario.Gate.AttemptId, link.GateReceipt.AttemptId);
        Assert.Equal(scenario.Gate.Evidence, link.GateReceipt.Evidence);
        Assert.Equal("reused", envelope.Timing?.Baseline.Status);
        Assert.Empty(envelope.Receipt.Artifacts);
        Assert.All(envelope.Receipt.CandidateArtifacts!, artifact =>
            Assert.Equal(scenario.Store.ResultDirectory(request.Key), Path.GetDirectoryName(artifact.Path)));
        Assert.Equal(result.Artifacts, scenario.Store.ReadVerifiedCheck(request.Key, request.ProofIdentity)!.Artifacts);

        var retained = scenario.Finding with
        {
            Reason = null, Feedback = result.Feedback, Proof = result.Proof, LaneEnvironmentVerified = true,
            CandidateArtifacts = result.CandidateArtifacts!, BaselineArtifacts = result.Artifacts
        };
        scenario.Store.Retain(scenario.Goal.Id.Value, [retained]);
        Assert.Empty(SoloBaselineRepairCoordinator.SoloRepairFindings(scenario.Store, scenario.Goal,
            request.CheckoutSha, request.BaselineSha));

        if (tamper)
        {
            // Mutate the external TRX after a successful retained finding evaluation.
            File.AppendAllText(scenario.GateArtifact.Path, "tampered");
            Assert.Equal("unresolved", scenario.Store.ReadVerifiedCheck(request.Key, request.ProofIdentity)?.Outcome);
            Assert.NotNull(Assert.Single(SoloBaselineRepairCoordinator.SoloRepairFindings(scenario.Store, scenario.Goal,
                request.CheckoutSha, request.BaselineSha)).Reason);
        }
        if (envelopeLocation == "temporary")
            File.Move(scenario.EnvelopePath, scenario.EnvelopePath + ".tmp");
        var recovered = scenario.Recover(request);
        if (tamper)
            Assert.Null(recovered);
        else
        {
            Assert.Equal("introduced", recovered?.Outcome);
            Assert.Equal(scenario.GateArtifact, Assert.Single(recovered!.Artifacts));
            Assert.Equal(scenario.EnvelopePath, recovered.Proof!.Path);
        }
    }

    [Fact]
    public void Link_does_not_authorize_foreign_ordinary_artifacts_and_legacy_envelopes_still_read()
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        var result = scenario.Run(request);
        var envelope = scenario.ReadEnvelope();
        var root = scenario.Store.ResultDirectory(request.Key);
        var candidate = Assert.Single(result.CandidateArtifacts!);

        File.WriteAllBytes(scenario.EnvelopePath, JsonSerializer.SerializeToUtf8Bytes(envelope with
        {
            Receipt = envelope.Receipt with { CandidateArtifacts = [scenario.GateArtifact] }
        }));
        Assert.Equal("solo-foreign-artifact", Assert.Throws<InvalidDataException>(() =>
            SoloBaselineRepairStore.ReadVerifierResult(scenario.EnvelopePath, root, request.ProofIdentity)).Message);

        File.WriteAllBytes(scenario.EnvelopePath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            envelope.Identity, envelope.ProjectBound, Receipt = result with { Artifacts = [candidate], Proof = null }
        }));
        Assert.Equal("introduced", SoloBaselineRepairStore.ReadVerifierResult(scenario.EnvelopePath, root, request.ProofIdentity).Outcome);
    }

    [Fact]
    public void Gate_proof_digest_is_rechecked_after_staging()
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Assert.Equal("introduced", scenario.Run(request).Outcome);
        File.AppendAllText(scenario.Gate.Evidence.Path, " ");
        Assert.Equal("unresolved", scenario.Store.ReadVerifiedCheck(request.Key, request.ProofIdentity)?.Outcome);
        Assert.Null(scenario.Recover(request));
    }

    [Theory]
    [InlineData("final")]
    [InlineData("temporary")]
    public void Recovery_rejects_a_self_consistent_substitute_gate_origin(string location)
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Assert.Equal("introduced", scenario.Run(request).Outcome);
        var substituted = RewriteBaseline(scenario, request, check => check, "substitute-attempt");
        if (location == "temporary") File.Move(scenario.EnvelopePath, scenario.EnvelopePath + ".tmp");

        Assert.Null(scenario.Recover(request));
        Assert.Equal("introduced", scenario.Recover(substituted)?.Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Linked_readback_requires_baseline_row_counts(bool executed)
    {
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Assert.Equal("introduced", scenario.Run(request).Outcome);
        var incomplete = RewriteBaseline(scenario, request, check => executed
            ? check with { ExecutedTestCount = 2 }
            : check with { DiscoveredTestCount = 2 });

        Assert.Null(scenario.Recover(incomplete));
        Assert.Throws<InvalidDataException>(() => ReadWithDigest(scenario, incomplete));
    }

    [Fact]
    public void Matching_remote_executor_ids_do_not_override_conflicting_trx_computers()
    {
        const string remote = "remote-executor=gate-executor";
        using var scenario = new SoloRepairGateFixture();
        var request = scenario.Request();
        Assert.Equal("introduced", scenario.Run(request).Outcome);
        var remoteRequest = RewriteBaseline(scenario, request, check => check with { ResultSummary = remote });
        var envelope = scenario.ReadEnvelope();
        var candidate = Assert.Single(envelope.Receipt.CandidateArtifacts!);
        var link = envelope.LinkedBaseline!;
        File.WriteAllBytes(scenario.EnvelopePath, JsonSerializer.SerializeToUtf8Bytes(envelope with
        {
            LinkedBaseline = link with { Host = remote }, CandidateReceiptSource = remote
        }));
        Assert.Equal("introduced", ReadWithDigest(scenario, remoteRequest).Outcome);

        SoloRepairGateFixture.WriteTrx(candidate.Path, false, "different-remote-computer", scenario.Finding.Identity);
        envelope = scenario.ReadEnvelope();
        File.WriteAllBytes(scenario.EnvelopePath, JsonSerializer.SerializeToUtf8Bytes(envelope with
        {
            Receipt = envelope.Receipt with
            {
                CandidateArtifacts = [candidate with { Sha256 = SoloBaselineRepairStore.Digest(File.ReadAllBytes(candidate.Path)) }]
            }
        }));
        Assert.Null(scenario.Recover(remoteRequest));
        Assert.Throws<InvalidDataException>(() => ReadWithDigest(scenario, remoteRequest));
    }

    private static SoloRepairCheckReceipt ReadWithDigest(SoloRepairGateFixture scenario, SoloRepairCheckRequest request) =>
        SoloBaselineRepairStore.ReadVerifierResult(scenario.EnvelopePath, Path.GetDirectoryName(scenario.EnvelopePath)!,
            request.ProofIdentity, SoloBaselineRepairStore.Digest(File.ReadAllBytes(scenario.EnvelopePath)));

    private static SoloRepairCheckRequest RewriteBaseline(SoloRepairGateFixture scenario, SoloRepairCheckRequest request,
        Func<AcceptanceCheckResult, AcceptanceCheckResult> rewrite, string? attempt = null)
    {
        var envelope = scenario.ReadEnvelope();
        var link = envelope.LinkedBaseline!;
        var proofPath = scenario.Gate.Evidence.Path;
        var proof = JsonSerializer.Deserialize<SoloAcceptanceFailureEvidence>(File.ReadAllBytes(proofPath))!;
        var retained = Assert.Single(proof.BaselineChecks);
        var check = rewrite(retained.Check);
        var identity = proof.Identity with { AttemptId = attempt ?? proof.Identity.AttemptId };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(proof with
        {
            Identity = identity,
            Baseline = proof.Baseline! with { Checks = [check] },
            BaselineChecks = [retained with { Check = check }]
        });
        File.WriteAllBytes(proofPath, bytes);
        var artifact = new SoloAcceptanceArtifact(proofPath, SoloBaselineRepairStore.Digest(bytes));
        var finding = request.Finding with { Proof = artifact, Attempt = identity.AttemptId };
        var proofIdentity = SoloBaselineRepairStore.FocusedProofIdentity(request.Key, finding, request.CheckoutSha,
            request.BaselineSha, request.RunBaseline, request.AllowCandidatePass);
        var updatedLink = link with { GateReceipt = identity with { Evidence = artifact }, Finding = finding };
        File.WriteAllBytes(scenario.EnvelopePath, JsonSerializer.SerializeToUtf8Bytes(envelope with
        {
            Identity = proofIdentity, LinkedBaseline = updatedLink
        }));
        return request with { Finding = finding, ProofIdentity = proofIdentity, LinkedBaseline = updatedLink };
    }
}

internal sealed class SoloRepairGateFixture : IDisposable
{
    private readonly SoloAttributedFailureRouteFixture _fixture = new();
    internal OrchestratorWorkspace Workspace { get; }
    internal SoloBaselineRepairStore Store { get; }
    internal SoloAcceptanceFailureReceipt Gate { get; }
    internal SoloAcceptanceArtifact GateArtifact { get; }
    internal SoloRepairFinding Finding { get; }
    internal Goal Goal => _fixture.Goal;
    internal SoloRepairTestVerifier Verifier { get; }
    internal string EnvelopePath => Path.Combine(Store.ResultDirectory(Key), "focused-result.json");
    private string Key { get; }

    internal SoloRepairGateFixture(string? fault = null)
    {
        Workspace = SoloRepairWorkflowTests.Workspace(_fixture);
        Store = new(Path.Combine(Workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var context = _fixture.Context;
        const string attempt = "gate-attempt";
        const string test = SoloAttributedFailureRouteFixture.First + "(value: 1)";
        const string filter = "FullyQualifiedName~" + SoloAttributedFailureRouteFixture.First;
        const string project = SoloAttributedFailureRouteFixture.Project;
        Finding = new(context.CandidateSha, context.MainSha, context.MainSha, "solo tests", test,
            project, $"{project}: {filter}", FocusedEvidenceManifestChecks.FocusedTestCheckName(project, filter),
            false, attempt, null, [], [], "original candidate attribution did not confirm");

        var gateCandidatePath = Path.Combine(_fixture.Root, "gate-candidate.trx");
        var gateBaselinePath = Path.Combine(_fixture.Root, "gate-baseline.trx");
        var baselinePassed = fault != "baseline-failed";
        var baselineHost = fault switch { "different-host" => "another-host", "missing-host" => null, _ => Environment.MachineName };
        WriteTrx(gateCandidatePath, false, Environment.MachineName, test);
        var baselineTest = fault == "different-case" ? test.Replace("1", "2", StringComparison.Ordinal) : test;
        WriteTrx(gateBaselinePath, baselinePassed, baselineHost,
            fault == "duplicate-row" ? [test, test] : [baselineTest]);
        var candidate = Assert.Single(SoloRepairEvidenceTests.FocusedResult(Finding, context.CandidateSha, gateCandidatePath,
            false, true, test).Checks) with { Name = Finding.Check, TestResultAttemptId = attempt };
        var baseline = Assert.Single(SoloRepairEvidenceTests.FocusedResult(Finding, context.MainSha, gateBaselinePath,
            baselinePassed, true, test, FindingEvidenceArm.Baseline).Arms!);
        if (fault == "remote-baseline")
        {
            baseline = baseline with { Checks = [Assert.Single(baseline.Checks) with { ResultSummary = "remote-executor=gate-executor" }] };
        }
        if (fault is "remote-baseline" or "local-only-remote-layout")
        {
            var configuration = RemoteLaneExecutorConfiguration.ResolveStorePath(_fixture.Repo);
            Directory.CreateDirectory(Path.GetDirectoryName(configuration)!);
            File.WriteAllText(configuration, """
                { "executors": [{ "id": "gate-executor" }], "lanes": ["focused"], "focusedEvidence": { "mode": "remote-first" } }
                """);
        }
        var main = fault == "different-main" ? new string('a', 40) : context.MainSha;
        var binding = new SoloAcceptanceCheckBinding(Finding.Check, test, Finding.BaselineCheck!);
        Gate = SoloAcceptanceFailureEvidenceWriter.Capture(new(attempt, Goal.Id.Value, _fixture.Repo,
            context.CandidateTreeSha, main, context.CandidateSha, Path.Combine(_fixture.Root, attempt), null, Environment.ProcessId, null),
            context.MainSha, [candidate], baseline, fault == "duplicate-binding" ? [binding, binding] : [binding]);
        GateArtifact = Assert.Single(Assert.Single(JsonSerializer.Deserialize<SoloAcceptanceFailureEvidence>(
            File.ReadAllBytes(Gate.Evidence.Path))!.BaselineChecks).Artifacts);
        Finding = Finding with { Main = main, Proof = Gate.Evidence };
        _fixture.Record(new(false, [candidate], FailedChecks: [candidate.Name], BranchHeadSha: context.CandidateSha,
            MainHeadSha: main, AttemptId: attempt, SoloFailureReceipt: Gate));
        if (fault == "proof-digest") File.AppendAllText(Gate.Evidence.Path, " ");
        if (fault == "trx-digest") File.AppendAllText(GateArtifact.Path, " ");

        Key = SoloBaselineRepairStore.AttributionKey(Goal.Id.Value, Finding, context.CandidateSha, context.MainSha);
        Verifier = new(Finding, context.MainSha, _fixture.Root);
    }

    internal SoloRepairCheckRequest Request(bool runBaseline = true)
    {
        var main = _fixture.Context.MainSha;
        var candidate = _fixture.Context.CandidateSha;
        return new(Key, Finding, candidate, main, runBaseline, true,
            SoloBaselineRepairStore.FocusedProofIdentity(Key, Finding, candidate, main, runBaseline, true), Goal.Id.Value)
        {
            LinkedBaseline = runBaseline
                ? SoloAcceptanceFailureReceiptReader.FindLinkedGateBaseline(Goal, Finding, candidate, main, true) : null
        };
    }

    internal SoloRepairCheckReceipt Run(SoloRepairCheckRequest request) => SoloRepairCheckRunner.Run(Workspace, Store, Verifier,
        (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(Workspace.OrchestratorDirectory), request);

    internal SoloRepairVerifierResult ReadEnvelope() =>
        JsonSerializer.Deserialize<SoloRepairVerifierResult>(File.ReadAllBytes(EnvelopePath))!;

    internal SoloRepairCheckReceipt? Recover(SoloRepairCheckRequest request)
    {
        var independent = new SoloBaselineRepairStore(Path.Combine(Workspace.OrchestratorDirectory, "recovery.db"));
        SoloBaselineRepairTransitions.Apply(independent, new SoloRepairCheckEvent.Claim(request.Key), TimeProvider.System);
        var pair = new SoloRepairAttributionPair(Goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(Finding),
            request.CheckoutSha, request.BaselineSha);
        var observation = new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), "Recover staged envelope",
            new(request.Key, request.ProofIdentity, MovedPair: false));
        return SoloBaselineRepairTransitions.Apply(independent, observation, TimeProvider.System).Reconciled;
    }

    internal static void WriteTrx(string path, bool passed, string? host, params string[] tests)
    {
        SoloAttributedFailureRouteFixture.WriteTrx(path, passed, tests);
        if (host is null) return;
        var xml = XDocument.Load(path);
        foreach (var row in xml.Descendants("UnitTestResult")) row.SetAttributeValue("computerName", host);
        xml.Save(path);
    }

    public void Dispose() => _fixture.Dispose();
}

internal sealed class SoloRepairTestVerifier(SoloRepairFinding finding, string main, string root) : IGoalAcceptanceVerifier
{
    internal List<FindingEvidenceArm> Arms { get; } = [];
    internal Action<IAcceptanceRunExecutionContext, FindingEvidenceArm>? Report { get; set; }
    internal bool CandidatePasses { get; set; }
    internal string CandidateHost { get; set; } = Environment.MachineName;

    public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
        string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
        DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
    {
        var candidate = Read(FindingEvidenceArm.Candidate, GoalWorktrees.ResolveRequiredRef(worktreePath, "HEAD"), CandidatePasses);
        var baseline = runBaselineArm ? Read(FindingEvidenceArm.Baseline, main, passed: true) : null;
        return Task.FromResult(candidate with
        {
            Arms = baseline is null ? candidate.Arms : [Assert.Single(candidate.Arms!), Assert.Single(baseline.Arms!)]
        });

        FocusedEvidenceRunResult Read(FindingEvidenceArm arm, string sha, bool passed)
        {
            Arms.Add(arm);
            Report?.Invoke((IAcceptanceRunExecutionContext)executionOwner, arm);
            var trx = Path.Combine(root, $"focused-{arm}-{Arms.Count}.trx");
            SoloRepairGateFixture.WriteTrx(trx, passed, arm == FindingEvidenceArm.Candidate ? CandidateHost : Environment.MachineName,
                finding.Identity);
            return SoloRepairEvidenceTests.FocusedResult(finding with { Request = request }, sha, trx, passed, true, finding.Identity, arm);
        }
    }

    public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
        IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
        IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException("Unexpected full acceptance invocation.");
}

using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Each test owns a repository copy, SQLite store and build storage.
public sealed class PassedMergeTrainReceiptInvalidationTests(CohortCandidateTemplate template)
    : AcceptanceCohortWorkflowTests, IClassFixture<CohortCandidateTemplate>
{
    private const string TrxName = "train-green.trx";
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Fact]
    public void PostGateProjectionChange_InvalidatesReceiptWithBindingChangedAndExcludesItForEveryMember()
    {
        using var train = CreatePassedTrain();
        var staleSelection = StaleSelection(train.Selection);
        var run = train.Replay(staleSelection);
        Assert.Equal(train.Receipt.ReceiptId, run.Receipt?.ReceiptId);

        var reopened = new MergeTrainAcceptanceStore(train.StorePath);
        var invalidation = Assert.IsType<MergeTrainReceiptInvalidation>(
            reopened.TryReadInvalidation(train.Receipt.Identity.Value));
        Assert.Equal(train.Receipt.ReceiptId, invalidation.ReceiptId);
        Assert.Equal(MergeTrainInvalidationReason.BindingChanged, invalidation.Reason);
        Assert.Equal($"Post-gate Ready projection changed for goal {staleSelection.Members[0].GoalId.Value}.",
            invalidation.Detail);
        Assert.All(train.Goals, goal =>
        {
            Assert.Empty(train.Store.ReadPassedReceiptsForGoal(goal.Id));
            Assert.Empty(reopened.ReadPassedReceiptsForGoal(goal.Id));
        });

        var laterReplay = train.Replay(staleSelection);
        Assert.Equal("outcome=replay-miss receipt=none", laterReplay.Detail);
        Assert.Null(laterReplay.Receipt);
        Assert.Equal(0, train.Verifier.RunCount);
    }

    [Fact]
    public void InvalidatedReceipt_IsAbsentToIdentityLookupAndFreshSaveWritesNewReceiptAfterReopen()
    {
        using var train = CreatePassedTrain();
        _ = train.Replay(StaleSelection(train.Selection));
        var identity = train.Receipt.Identity.Value;
        var reopened = new MergeTrainAcceptanceStore(train.StorePath);
        Assert.Null(reopened.TryReadReceipt(identity));

        var freshTrx = WritePassingTrx(Path.Combine(train.Repo, "fresh"), TrxName);
        File.AppendAllText(freshTrx, "\n<!-- fresh gate -->");
        var fresh = train.Receipt with
        {
            CompletedAt = train.Receipt.CompletedAt.AddSeconds(1),
            GateTestResultPaths = [freshTrx]
        };
        Assert.Equal(fresh.CompletedAt, reopened.SaveGateReceipt(fresh).CompletedAt);

        var stored = new MergeTrainAcceptanceStore(train.StorePath);
        var receipt = Assert.IsType<MergeTrainReceipt>(stored.TryReadReceipt(identity));
        Assert.Equal(fresh.ReceiptId, receipt.ReceiptId);
        Assert.Equal(fresh.CompletedAt, receipt.CompletedAt);
        Assert.Equal(File.ReadAllText(freshTrx), File.ReadAllText(Assert.Single(receipt.GateTestResultPaths)));
        Assert.True(receipt.HasAuthoritativeLandingEvidence);
        Assert.Null(stored.TryReadInvalidation(identity));
        Assert.All(train.Goals, goal =>
            Assert.Equal(fresh.CompletedAt, Assert.Single(stored.ReadPassedReceiptsForGoal(goal.Id)).CompletedAt));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public async Task PostGateProjectionChange_FreshGateAdmittedWithinTwoTicks()
    {
        await Task.Yield();
        using var train = CreatePassedTrain();
        var pending = new BackgroundGateStartHarness();
        pending.Capture(train.Driver);

        _ = train.Replay(StaleSelection(train.Selection));
        var identity = train.Receipt.Identity.Value;
        Assert.Equal(MergeTrainInvalidationReason.BindingChanged, train.Store.TryReadInvalidation(identity)?.Reason);
        Assert.Equal(0, pending.StartCount);
        Assert.Equal(0, train.Verifier.RunCount);

        var logPath = Path.Combine(train.Repo, "invalidation-conduct.jsonl");
        var loop = new ConductorBatchLoop(conductEventLogWriter: new ConductEventLogWriter(logPath));
        var admissionTick = 0;
        AdmissionFactsTestData.Warm(train.Driver, train.Kernel);
        loop.Run(train.Kernel, train.Driver, Policy, Path.Combine(train.Repo, "stop-does-not-exist"),
            maxIterations: 2, watchInterval: TimeSpan.FromSeconds(1), sleepFunc: _ => false, onTick: tick =>
            {
                AssertNoReceiptHold(tick.ProgressLines ?? []);
                if (pending.PendingCount > 0)
                {
                    Assert.Equal(0, admissionTick);
                    admissionTick = tick.Tick;
                    Assert.All(train.Goals, goal =>
                        Assert.Contains(goal.Id.Value, train.Driver.GetActiveCohortGateMemberGoalIds()));
                    pending.RunPending();
                }
                if (tick.Tick < 2) AdmissionFactsTestData.Warm(train.Driver, train.Kernel);
            });

        Assert.InRange(admissionTick, 1, 2);
        Assert.Equal(1, pending.StartCount);
        Assert.Equal(1, train.Verifier.RunCount);
        Assert.Null(train.Store.TryReadInvalidation(identity));
        Assert.True(train.Store.TryReadReceipt(identity)?.HasAuthoritativeLandingEvidence);
        AssertNoReceiptHold(File.ReadLines(logPath));
    }

    [Fact]
    public void PostGateProjectionChange_HoldNamesConductorOwnerAndFreshGateNextStep()
    {
        using var train = CreatePassedTrain();
        var run = train.Replay(StaleSelection(train.Selection));
        AssertOwnedHold(run.Detail);
        Assert.Equal(train.Goals.Length, run.MemberResults.Count);
        Assert.All(train.Goals, goal =>
        {
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(run.MemberResults[goal.Id.Value].Outcome);
            AssertOwnedHold(hold.Reason);
        });
    }

    [Fact]
    public void UnchangedProjection_PassedTrainLandsAndReceiptIsNotInvalidated()
    {
        using var train = CreatePassedTrain();
        var run = train.Replay(train.Selection);
        Assert.StartsWith("outcome=passed", run.Detail);
        Assert.Equal(train.Goals.Length, run.MemberResults.Count);
        Assert.All(train.Goals, goal =>
        {
            Assert.True(run.MemberResults[goal.Id.Value].WasExecuted);
            var landing = Assert.Single(train.Store.ReadFinalizedLandingsForGoal(goal.Id));
            Assert.Equal(train.Receipt.ReceiptId, landing.ReceiptId);
        });
        var identity = train.Receipt.Identity.Value;
        Assert.Null(train.Store.TryReadInvalidation(identity));
        Assert.Equal(train.Receipt.ReceiptId, train.Store.TryReadReceipt(identity)?.ReceiptId);
        Assert.Equal(0, train.Verifier.RunCount);
    }

    private static void AssertOwnedHold(string detail)
    {
        Assert.Contains("owner: conductor", detail, StringComparison.Ordinal);
        Assert.Contains("fresh gate on the current projection at the next admission", detail, StringComparison.Ordinal);
    }

    private static void AssertNoReceiptHold(IEnumerable<string> lines) =>
        Assert.DoesNotContain(lines, line =>
            line.Contains("TRAIN_RECEIPT_HELD", StringComparison.Ordinal) ||
            line.Contains("TRAIN_RECEIPT_RELEASED", StringComparison.Ordinal) ||
            line.Contains("reason=PassedTrainReceiptHeld", StringComparison.Ordinal) ||
            line.Contains("post-gate binding changed", StringComparison.Ordinal));

    private static ConductorMergeTrainSelection StaleSelection(ConductorMergeTrainSelection current)
    {
        var member = current.Members[0];
        // Resource keys participate in Ready equality but leave the receipt identity intact.
        var stale = new GateReadyCandidateProjection(member.GoalId, member.LifecycleState, member.VerificationState,
            member.ChangeRiskTier, member.AutoPromotionDisposition, member.LandingPaths,
            [.. member.ResourceKeys, "stale-resource-key"], member.MergeEvidence);
        return new ConductorMergeTrainSelection([stale, .. current.Members.Skip(1)]);
    }

    private PassedTrain CreatePassedTrain()
    {
        string[] paths =
        [
            "tests/Mcg.AgentOrchestrator.Core.Tests/TrainFirst.cs",
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TrainSecond.cs",
            "tests/Mcg.AgentOrchestrator.Dashboard.Tests/TrainThird.cs"
        ];
        var copy = template.Copy("receipt-invalidation", paths.Length, (repo, ids) =>
        {
            AddAcceptanceManifest(repo);
            for (var index = 0; index < ids.Length; index++)
                CreateWorktreeCandidate(repo, ids[index], paths[index], $"member {index}");
        });
        try
        {
            const string criterion = "The full acceptance gate passes";
            var kernel = new AgentOrchestratorKernel();
            var goals = paths.Select((_, index) =>
            {
                var goal = copy.CreateCompletedGoal(kernel, index, $"Train member {index}");
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, [criterion],
                    VerificationClass.TestVerifiable, [], [])
                {
                    AcceptanceGateOwnedAcceptanceCriteria = [criterion]
                });
                kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "test",
                    CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: copy.Revisions[index]);
                return goal;
            }).ToArray();
            var workspace = OrchestratorWorkspace.ForDirectory(copy.Repo);
            var verifier = new SequenceAcceptanceVerifier(
            [
                new AcceptanceVerificationResult(true, false, 0, null,
                    Checks: [new AcceptanceCheckResult("fresh train gate", true, 0, null)],
                    TestResultPaths: [WritePassingTrx(workspace.OrchestratorDirectory, "fresh-train-green.trx")])
            ]);
            var cleanup = CreateIsolatedCleanupContext(copy.Repo);
            var driver = new ConductorDriver(kernel, workspace, verifier, AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: true, cleanupHooks: cleanup.Hooks);
            var selection = ProjectTrainSelection(driver, goals);
            var main = selection.Members[0].MainRevision;
            var bound = selection.BindMembers(id => kernel.GetGoal(id).AuthoritativeBrief.Version);
            using var train = GoalWorktrees.CreateMergeTrainWorkspace(copy.Repo, main, bound,
                Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, cleanup.Hooks);
            Assert.Empty(train.Ejections);
            Assert.Equal(goals.Length, train.Members.Count);
            var changedFiles = train.Members.SelectMany(member => member.LandingPaths)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var manifest = ((IGoalAcceptanceVerifier)verifier).ComputeEffectivePlanIdentity(train.Path, changedFiles);
            var identity = MergeTrainIdentity.Create(train.Members, main, train.TreeRevision, manifest);
            var storePath = Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db");
            var store = new MergeTrainAcceptanceStore(storePath);
            var receipt = store.SaveGateReceipt(new MergeTrainReceipt(
                $"merge-train-receipt-{identity.Value[(MergeTrainIdentity.Version.Length + 1)..]}",
                identity, MergeTrainGateOutcome.Passed, DateTimeOffset.UnixEpoch, 0, [], 0,
                [WritePassingTrx(workspace.OrchestratorDirectory, TrxName)], ValidForLanding: true));
            Assert.All(goals, goal => Assert.Equal(receipt.ReceiptId,
                Assert.Single(store.ReadPassedReceiptsForGoal(goal.Id)).ReceiptId));
            return new(copy.Repo, kernel, goals, driver, verifier, selection, storePath, store, receipt);
        }
        catch
        {
            DeleteDirectory(copy.Repo);
            throw;
        }
    }

    private sealed record PassedTrain(string Repo, AgentOrchestratorKernel Kernel, Goal[] Goals,
        ConductorDriver Driver, SequenceAcceptanceVerifier Verifier, ConductorMergeTrainSelection Selection,
        string StorePath, MergeTrainAcceptanceStore Store, MergeTrainReceipt Receipt) : IDisposable
    {
        internal ConductorMergeTrainRunResult Replay(ConductorMergeTrainSelection selection) =>
            Driver.RunMergeTrain(selection, Goals, Policy, landFromReceiptOnly: true);

        public void Dispose() => DeleteDirectory(Repo);
    }
}

using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;

// Parallel-safe: every case owns its repository, kernel and journal; build effects are injected.
public sealed class ConductorConflictIntegrationScopeTests
{
    [Fact]
    public async Task StructuredGrantAnswer_AdmitsExactlyItsPathWithoutSecondWait()
    {
        using var fixture = new IntegrationScopeFixture();
        var (answer, _, coordinator) = ArrangeGrantAnswer(fixture, @"./src\.\Other.cs");
        var applied = await ApplyGrantAnswer(fixture, answer, coordinator);
        Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
        Assert.Contains("`src/Other.cs`", fixture.Goal.AuthoritativeBrief.Text);
        using var journal = JsonDocument.Parse(fixture.Base.Entry.Detail!);
        var decision = Assert.Single(journal.RootElement.GetProperty("ScopeDecisions").EnumerateArray());
        var approval = decision.GetProperty("Request").Deserialize<IntegrationScopeAuthorization>()!;
        Assert.Equal(IntegrationScopeAction.Approve, approval.Action);
        Assert.Equal(new[] { "src/Other.cs" }, approval.Paths);
        Assert.Equal(fixture.Goal.Id.Value, approval.GoalId);
        Assert.Equal(fixture.RoundId, approval.RoundId);
        Assert.Equal(fixture.Base.GitFixture.OriginalHead, approval.OriginalHead);
        Assert.Equal(fixture.Base.GitFixture.MainHead, approval.MainSha);
        Assert.Equal(answer.Actor, decision.GetProperty("Actor").GetString());
        Assert.Equal(answer.Channel, decision.GetProperty("Channel").GetString());
        Assert.Equal(answer.AuthenticationAssurance, decision.GetProperty("AuthenticationAssurance").GetString());
        Assert.Equal(answer.CreatedAt, decision.GetProperty("RequestedAt").GetDateTimeOffset());
        Assert.False(journal.RootElement.GetProperty("ScopeRequired").GetBoolean());

        var admission = fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.True(admission.CanDispatch);
        Assert.Equal(approval.Paths, admission.ApprovedAdditionalPaths);
        fixture.Base.Resolve(outside: true);
        Assert.Null(fixture.Reload().Validate(fixture.Goal));
        Assert.DoesNotContain(fixture.Kernel.HumanInputRequests, ConductorConflictIntegration.IsScopeRequirement);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task StructuredGrantAnswerReplay_PreservesItsOriginalRoundSelection(bool openRound, bool replacementRound)
    {
        using var fixture = new IntegrationScopeFixture();
        var (answer, _, coordinator) = ArrangeGrantAnswer(fixture, "src/Other.cs");
        var roundBeforeAnswer = fixture.Base.Entry.Detail!;
        if (!openRound)
            GoalOperationJournal.Failed(fixture.Base.GitFixture.Repository, fixture.Goal,
                ConductorConflictIntegration.OperationName, roundBeforeAnswer);
        var snapshot = fixture.Kernel.ExportSnapshot();
        var stored = await fixture.Store.EnqueueAsync(answer);
        coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
        Assert.Equal(OperatorIntentStatus.Claimed, (await fixture.Store.GetAsync(stored.Id))!.Status);
        var afterAnswer = fixture.Base.Entry.Detail!;
        using var journal = JsonDocument.Parse(afterAnswer);
        var decisions = journal.RootElement.GetProperty("ScopeDecisions");
        if (openRound)
            Assert.Single(decisions.EnumerateArray());
        else
            Assert.Equal(JsonValueKind.Null, decisions.ValueKind);
        Assert.Contains("`src/Other.cs`", fixture.Goal.AuthoritativeBrief.Text);

        if (replacementRound)
        {
            if (openRound)
                GoalOperationJournal.Failed(fixture.Base.GitFixture.Repository, fixture.Goal,
                    ConductorConflictIntegration.OperationName, afterAnswer);
            var replacement = System.Text.Json.Nodes.JsonNode.Parse(roundBeforeAnswer)!;
            replacement["RoundId"] = Guid.NewGuid().ToString("N");
            GoalOperationJournal.Begin(fixture.Base.GitFixture.Repository, fixture.Goal,
                ConductorConflictIntegration.OperationName, replacement.ToJsonString());
        }

        // Recover from the pre-answer kernel state with the durable answer receipt and scope journal.
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot);
        var goal = kernel.GetGoal(fixture.Goal.Id);
        var restarted = GrantCoordinator(fixture);
        restarted.ExecutePending(kernel, goal);
        restarted.CompletePersisted([goal.Id]);
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Store.GetAsync(stored.Id))!.Status);
        Assert.Contains("`src/Other.cs`", goal.AuthoritativeBrief.Text);
        using var replayed = JsonDocument.Parse(fixture.Base.Entry.Detail!);
        if (replacementRound)
            Assert.Equal(JsonValueKind.Null, replayed.RootElement.GetProperty("ScopeDecisions").ValueKind);
        else
            Assert.Equal(afterAnswer, fixture.Base.Entry.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredGrantAnswerReplay_WithObsoleteApproval_FinishesTheBriefEdit(bool decisionRecorded)
    {
        using var fixture = new IntegrationScopeFixture();
        var (answer, request, _) = ArrangeGrantAnswer(fixture, "src/Other.cs");
        var git = fixture.Base.GitFixture;
        var interrupted = false;
        void InterruptAfterAnswer(bool atReceipt)
        {
            if (atReceipt != decisionRecorded || !request.IsCompleted || interrupted) return;
            interrupted = true;
            throw new InvalidOperationException("Fixture interrupted the answer before scope approval.");
        }

        var coordinator = GrantCoordinator(fixture, utcNow: () =>
        {
            InterruptAfterAnswer(atReceipt: false);
            return DateTimeOffset.UtcNow;
        }, scopeOwner: kernel =>
        {
            InterruptAfterAnswer(atReceipt: true);
            return fixture.Reload(kernel);
        });
        var stored = await ApplyGrantAnswer(fixture, answer, coordinator);
        Assert.True(interrupted);
        Assert.True(request.IsCompleted);
        Assert.Equal(OperatorIntentStatus.Claimed, stored.Status);
        Assert.DoesNotContain("`src/Other.cs`", fixture.Goal.AuthoritativeBrief.Text);
        var decisions = CollaborationItemStore.ForDirectory(OrchestratorWorkspace.ForDirectory(git.Repository).OrchestratorDirectory);
        var answerDecision = await decisions.GetDecisionStateAsync($"answer-{stored.Id}");
        Assert.NotNull(answerDecision);
        Assert.Equal(decisionRecorded, answerDecision.Receipt is not null);

        if (decisionRecorded)
        {
            Git(git.Repository, "commit", "--allow-empty", "-m", "Advance main before answer recovery");
            Assert.NotEqual(git.MainHead, Git(git.Repository, "rev-parse", "main").Trim());
        }
        else
        {
            GoalOperationJournal.Failed(git.Repository, fixture.Goal,
                ConductorConflictIntegration.OperationName, fixture.Base.Entry.Detail!);
        }

        var restarted = GrantCoordinator(fixture);
        restarted.ExecutePending(fixture.Kernel, fixture.Goal);
        restarted.CompletePersisted([fixture.Goal.Id]);
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Store.GetAsync(stored.Id))!.Status);
        Assert.Contains("`src/Other.cs`", fixture.Goal.AuthoritativeBrief.Text);
        using var journal = JsonDocument.Parse(fixture.Base.Entry.Detail!);
        Assert.Equal(JsonValueKind.Null, journal.RootElement.GetProperty("ScopeDecisions").ValueKind);
    }

    [Fact]
    public async Task StructuredGrantAnswer_WithLegacyRound_AppliesBriefGrantWithoutApproval()
    {
        using var fixture = new IntegrationScopeFixture();
        var (answer, _, coordinator) = ArrangeGrantAnswer(fixture, "src/Other.cs");
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(fixture.Base.Entry.Detail!)!;
        legacy["RoundId"] = null;
        GoalOperationJournal.Begin(fixture.Base.GitFixture.Repository, fixture.Goal,
            ConductorConflictIntegration.OperationName, legacy.ToJsonString());

        Assert.Equal(OperatorIntentStatus.Applied, (await ApplyGrantAnswer(fixture, answer, coordinator)).Status);
        Assert.Contains("`src/Other.cs`", fixture.Goal.AuthoritativeBrief.Text);
        using var journal = JsonDocument.Parse(fixture.Base.Entry.Detail!);
        Assert.Equal(JsonValueKind.Null, journal.RootElement.GetProperty("ScopeDecisions").ValueKind);
    }

    [Fact]
    public async Task StructuredGrantAnswer_LeavesUngrantedCandidatePathInTypedWait()
    {
        using var fixture = new IntegrationScopeFixture();
        var (answer, _, coordinator) = ArrangeGrantAnswer(fixture, "src/Granted.cs");
        Assert.Equal(OperatorIntentStatus.Applied, (await ApplyGrantAnswer(fixture, answer, coordinator)).Status);
        var admission = fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.True(admission.CanDispatch);
        Assert.Equal(new[] { "src/Granted.cs" }, admission.ApprovedAdditionalPaths);
        fixture.Base.Resolve(outside: true);
        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", fixture.Reload().Validate(fixture.Goal));
        var wait = Assert.Single(fixture.Kernel.HumanInputRequests, ConductorConflictIntegration.IsScopeRequirement);
        Assert.False(wait.IsCompleted);
        Assert.Contains("src/Other.cs", wait.Question);
        Assert.DoesNotContain("src/Granted.cs", wait.Question);
        fixture.Base.GitFixture.AssertRestored();
    }

    [Fact]
    public async Task StructuredGrantAnswer_WithNonLocalActor_RejectsTheWholeAnswer()
    {
        using var fixture = new IntegrationScopeFixture();
        var (answer, request, coordinator) = ArrangeGrantAnswer(fixture, "src/Other.cs");
        var brief = fixture.Goal.AuthoritativeBrief;
        var round = fixture.Base.Entry.Detail;
        var rejected = await ApplyGrantAnswer(fixture, answer with { AuthenticationAssurance = "remote" }, coordinator);
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        Assert.Contains("Integration scope requires a human local operator.", rejected.Outcome);
        Assert.False(request.IsCompleted);
        Assert.Equal(brief, fixture.Goal.AuthoritativeBrief);
        Assert.Equal(round, fixture.Base.Entry.Detail);
    }

    private static (OperatorIntentRecord Answer, HumanInputRequest Request, OperatorIntentCoordinator Coordinator)
        ArrangeGrantAnswer(IntegrationScopeFixture fixture, string path)
    {
        fixture.Kernel.ReviseGoalBrief(fixture.Goal.Id, "## Scope\n- `src/Widget.cs` — resolve the conflict\n");
        var request = fixture.Kernel.RequestHumanInput(fixture.Goal.Id, fixture.Base.Developer.Id, "May I edit the adjacent seam?");
        var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput, request.Id.Value,
            fixture.Goal.Id.Value, "Proceed with this grant.", OperatorActorKind.Human,
            ScopeGrant: new OperatorScopeGrant(path, "Preserve adjacent behavior", IsNew: true));
        var answer = fixture.Intent() with
        {
            Verb = OperatorIntentVerbs.Answer,
            PayloadJson = JsonSerializer.Serialize(payload, OperatorIntentJson.Options),
            Actor = "scope-operator",
            Channel = "operator-cli"
        };
        return (answer, request, GrantCoordinator(fixture));
    }

    private static OperatorIntentCoordinator GrantCoordinator(IntegrationScopeFixture fixture,
        Func<DateTimeOffset>? utcNow = null, Func<AgentOrchestratorKernel, ConductorConflictIntegration>? scopeOwner = null)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(fixture.Base.GitFixture.Repository);
        return new(fixture.Store, utcNow: utcNow, decisions: CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
            goalStateVersionResolver: _ => 0)
        {
            IntegrationScopeOwner = scopeOwner ?? (kernel => fixture.Reload(kernel)),
            ScopeGrantCheckout = _ => fixture.Base.GitFixture.Worktree
        };
    }

    private static async Task<OperatorIntentRecord> ApplyGrantAnswer(
        IntegrationScopeFixture fixture, OperatorIntentRecord answer, OperatorIntentCoordinator coordinator)
    {
        var stored = await fixture.Store.EnqueueAsync(answer);
        coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
        coordinator.CompletePersisted([fixture.Goal.Id]);
        return (await fixture.Store.GetAsync(stored.Id))!;
    }

    [Fact]
    public void LegacyClarificationRetry_RequiresScopeBeforeMergeWithoutParsingAnswer()
    {
        using var fixture = new IntegrationScopeFixture();
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Base.Developer.Id, "Historical clarification",
            RetryCause.ContractClarification, authoritativeRetryFeedback: true);
        Assert.False(fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal).CanDispatch);
        Assert.Single(fixture.Kernel.HumanInputRequests.Where(item => !item.IsCompleted));
        fixture.Base.GitFixture.AssertRestored();
        fixture.Owner.ApplyScope(fixture.Goal, fixture.Intent(IntegrationScopeAction.OriginalOnly));
        Assert.True(fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal).CanDispatch);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Base.Developer, fixture.Base.GitFixture.Worktree));
    }

    [Fact]
    public void SameOpenRoundRetry_ReusesGrantAndRecapturesAdmission()
    {
        using var fixture = new IntegrationScopeFixture();
        fixture.Owner.ApplyScope(fixture.Goal, fixture.Intent());
        Assert.True(fixture.Owner.IntegrateMainBeforeDeveloperDispatch(fixture.Goal).CanDispatch);
        Git(fixture.Base.GitFixture.Worktree, "merge", "--abort");
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Base.Developer.Id, "Retry the same integration",
            RetryCause.MainDriftConflict, authoritativeRetryFeedback: true);
        var admitted = fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.True(admitted.CanDispatch);
        Assert.Equal(new[] { "src/Other.cs" }, admitted.ApprovedAdditionalPaths);
        Assert.True(ConductorConflictIntegrationMarker.Admits(fixture.Base.Developer, fixture.Base.GitFixture.Worktree));
        fixture.Base.Resolve(outside: true);
        Assert.Null(fixture.Reload().Validate(fixture.Goal));
    }

    [Fact]
    public void ReplacementRoundWithSameHeads_CannotInheritOrReplayOldGrant()
    {
        using var fixture = new IntegrationScopeFixture();
        var intent = fixture.Intent();
        fixture.Owner.ApplyScope(fixture.Goal, intent);
        var oldDetail = fixture.Base.Entry.Detail!;
        GoalOperationJournal.Failed(fixture.Base.GitFixture.Repository, fixture.Goal, ConductorConflictIntegration.OperationName, oldDetail);
        var replacement = oldDetail.Replace(fixture.RoundId, Guid.NewGuid().ToString("N"), StringComparison.Ordinal);
        var node = System.Text.Json.Nodes.JsonNode.Parse(replacement)!;
        node["ScopeDecisions"] = null;
        GoalOperationJournal.Begin(fixture.Base.GitFixture.Repository, fixture.Goal, ConductorConflictIntegration.OperationName, node.ToJsonString());
        fixture.Reload().ApplyScope(fixture.Goal, intent);
        Assert.Empty(fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal).ApprovedAdditionalPaths);
        fixture.Base.Resolve(outside: true);
        Assert.Contains("src/Other.cs", fixture.Reload().Validate(fixture.Goal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SameCandidate_OnlyExplicitAdjacentGrantPermitsRetention(bool approved)
    {
        using var fixture = new IntegrationScopeFixture();
        if (approved) fixture.Owner.ApplyScope(fixture.Goal, fixture.Intent());
        var admission = fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        Assert.Equal(DeveloperBranchIntegrationStatus.ConflictAdmitted, admission.Status);
        Assert.Equal(new[] { WidgetPath }, admission.ConflictPaths);
        Assert.Equal(approved ? new[] { "src/Other.cs" } : [], admission.ApprovedAdditionalPaths);
        var head = fixture.Base.Resolve(outside: true);
        var failure = fixture.Reload().Validate(fixture.Goal);
        if (approved)
        {
            Assert.Null(failure);
            Assert.Equal(head, Git(fixture.Base.GitFixture.Worktree, "rev-parse", "HEAD").Trim());
            Assert.Equal(GoalOperationStatus.Completed, fixture.Base.Entry.Status);
            Assert.Null(fixture.Reload().Validate(fixture.Goal));
        }
        else
        {
            Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", failure);
            fixture.Base.GitFixture.AssertRestored();
        }
    }

    [Fact]
    public void OneApprovedPath_DoesNotAuthorizeAnotherOrRequireAnEdit()
    {
        using var fixture = new IntegrationScopeFixture();
        fixture.Owner.ApplyScope(fixture.Goal, fixture.Intent(paths: ["src/Unused.cs"]));
        fixture.Owner.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        fixture.Base.Resolve(outside: true);
        Assert.Contains("src/Other.cs", fixture.Owner.Validate(fixture.Goal));
        fixture.Base.GitFixture.AssertRestored();

        using var unused = new IntegrationScopeFixture();
        unused.Owner.ApplyScope(unused.Goal, unused.Intent(paths: ["src/Unused.cs"]));
        unused.Owner.IntegrateMainBeforeDeveloperDispatch(unused.Goal);
        unused.Base.Resolve();
        Assert.Null(unused.Owner.Validate(unused.Goal));
    }

    [Theory]
    [InlineData("goal")]
    [InlineData("round")]
    [InlineData("original")]
    [InlineData("main")]
    [InlineData("principal")]
    [InlineData("terminal")]
    public void MismatchedAuthority_IsRejectedWithoutChangingRound(string dimension)
    {
        using var fixture = new IntegrationScopeFixture();
        var intent = fixture.Intent();
        var request = JsonSerializer.Deserialize<IntegrationScopeAuthorization>(intent.PayloadJson, OperatorIntentJson.Options)!;
        request = dimension switch
        {
            "goal" => request with { GoalId = Guid.NewGuid().ToString("N") },
            "round" => request with { RoundId = Guid.NewGuid().ToString("N") },
            "original" => request with { OriginalHead = new string('a', 40) },
            "main" => request with { MainSha = new string('b', 40) },
            _ => request
        };
        intent = intent with { PayloadJson = JsonSerializer.Serialize(request, OperatorIntentJson.Options),
            ActorKind = dimension == "principal" ? OperatorActorKind.Agent : OperatorActorKind.Human };
        if (dimension == "terminal")
            GoalOperationJournal.Failed(fixture.Base.GitFixture.Repository, fixture.Goal,
                ConductorConflictIntegration.OperationName, fixture.Base.Entry.Detail);
        var before = fixture.Base.Entry.Detail;
        Assert.Throws<InvalidOperationException>(() => fixture.Owner.ApplyScope(fixture.Goal, intent));
        Assert.Equal(before, fixture.Base.Entry.Detail);
        fixture.Base.GitFixture.AssertRestored();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Revocation_StopsFutureAdmissionsButPreservesCapturedScope(bool admitted)
    {
        using var fixture = new IntegrationScopeFixture();
        var approve = fixture.Intent();
        fixture.Owner.ApplyScope(fixture.Goal, approve);
        if (admitted) fixture.Owner.IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        fixture.Reload().ApplyScope(fixture.Goal, fixture.Intent(IntegrationScopeAction.Revoke, approvalId: approve.Id));
        fixture.Reload().ApplyScope(fixture.Goal, approve); // Redelivery cannot resurrect the grant.
        var result = fixture.Reload().IntegrateMainBeforeDeveloperDispatch(fixture.Goal);
        if (admitted)
        {
            Assert.True(result.CanDispatch);
            fixture.Base.Resolve(outside: true);
            Assert.Null(fixture.Reload().Validate(fixture.Goal));
        }
        else
        {
            Assert.False(result.CanDispatch);
            Assert.Equal(0, fixture.Base.InnerCalls);
            Assert.Single(fixture.Kernel.HumanInputRequests.Where(item => !item.IsCompleted));
            fixture.Base.GitFixture.AssertRestored();
        }
    }

    [Theory]
    [InlineData("../other.cs")]
    [InlineData("/root.cs")]
    [InlineData("src/*.cs")]
    [InlineData("src")]
    [InlineData(".git/config")]
    [InlineData(".git./config")]
    [InlineData(".orchestrator/state.db")]
    [InlineData("C:\\other.cs")]
    public void PathGrant_RejectsImplicitOrEscapingScope(string path)
    {
        using var fixture = new IntegrationScopeFixture();
        Assert.Throws<InvalidOperationException>(() => fixture.Owner.ApplyScope(fixture.Goal, fixture.Intent(paths: [path])));
        fixture.Base.GitFixture.AssertRestored();
    }
}

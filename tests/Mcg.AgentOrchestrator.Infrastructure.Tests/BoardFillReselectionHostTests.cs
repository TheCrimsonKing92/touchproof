using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private backlog, state and integration history with fake Author and filing boundaries.
public sealed class BoardFillReselectionHostTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Landed_slice_is_rechecked_then_retired_or_filed(bool stale)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        using var git = new InProcessGitFixture();
        // Match the .NET acceptance criterion in CliAuthorDraftCommandTests.ValidMarkdown.
        File.WriteAllText(Path.Combine(git.Repository, "App.sln"), "");
        var workspace = fixture.Workspace with { ExecutionDirectory = git.Repository, IntegrationBranch = git.Branch };
        var activeItem = await fixture.Store.AddAsync("Actively claimed item");
        var setupKernel = new AgentOrchestratorKernel();
        var ownerId = setupKernel.CreateGoal("Landed slice\nFollow-up slices: remaining scope").Id;
        var activeId = setupKernel.CreateGoal("Active slice").Id;
        setupKernel.SetGoalSourceBacklogItemLink(ownerId, fixture.Item.Id, SourceBacklogCoverage.Slice);
        setupKernel.SetGoalSourceBacklogItemLink(activeId, activeItem.Id, SourceBacklogCoverage.Slice);
        var snapshot = setupKernel.ExportSnapshot();
        setupKernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with
                { Status = goal.Id == ownerId.Value ? GoalStatus.Completed : GoalStatus.Active }).ToArray()
        });
        _ = StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(setupKernel);
        await repository.TransactAsync((current, _) =>
        {
            var claims = new SourceBacklogClaimStore(workspace.SqliteStatePath);
            claims.EnsureClaimForNewGoal(current, fixture.Item.Id, ownerId.Value, SourceBacklogCoverage.Slice);
            claims.EnsureClaimForNewGoal(current, activeItem.Id, activeId.Value, SourceBacklogCoverage.Slice);
            return Task.FromResult((ShouldSave: true, Result: true));
        });
        Assert.False(GoalLandingPostActions.AutoCloseSourceBacklogItem(setupKernel.GetGoal(ownerId), workspace.BacklogStorePath,
            kernel: setupKernel, integrateCommitSha: Repository.Head, stateDbPath: workspace.SqliteStatePath));
        var landed = (await fixture.Store.GetByExactIdAsync(fixture.Item.Id))!;
        Assert.Equal(BacklogItemStatus.Open, landed.Status);
        Assert.Single(landed.Notes.Where(note => note.Text.Contains("Recorded slice landing", StringComparison.Ordinal)));
        var tickSnapshot = setupKernel.ExportSnapshot();
        var tickKernel = AgentOrchestratorKernel.FromSnapshot(tickSnapshot with
        { Goals = tickSnapshot.Goals.Where(goal => goal.Id == activeId.Value).ToArray() });
        Assert.Equal(activeId, Assert.Single(tickKernel.Goals).Id);

        const string reason = "All remaining scope is delivered.";
        const string evidence = "docs/role-capability-matrix.md:1";
        var markdown = CliAuthorDraftCommandTests.ValidMarkdown.Replace("Observed in", "- Observed in") +
            "\nFollow-up slices: remaining scope\n";
        var json = stale
            ? JsonSerializer.Serialize(new { kind = "stale", staleKind = "delivered", reason,
                evidenceReferences = new[] { evidence }, implementingCommits = new[] { Repository.Head } })
            : JsonSerializer.Serialize(new { kind = "draft", markdown });
        var calls = 0;
        var fakeRepository = new Repository();
        var seams = new AuthorBriefDraftSeams((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new WorkerProcessRunResult(0, json, ""));
        }, fakeRepository);
        var policy = ConductorAutonomyPolicy.Permissive with
        { BoardFillMode = ConductorBoardFillMode.File, BoardFillTargetActiveGoals = 10, BoardFillMaxDraftsPerDay = 1 };
        var defaults = ConductorBoardFillHost.CreateDefault(workspace, () => policy);
        var intake = new BoardFillFilingTestFixture.IntakeFake();
        var store = new ConductorBoardFillDraftStore(ConductorBoardFillDraftStore.DefaultPath(workspace));
        var host = new ConductorBoardFillHost(store, (id, token) => AuthorBriefDraftService.Run(id,
            workspace, seams, TextWriter.Null, TextWriter.Null, token, includeBoardFillMetadata: true),
            () => BoardFillBacklogSnapshot.Read(workspace.BacklogStorePath), defaults._readiness,
            () => policy, new(workspace.ConductEventsLogPath),
            items => items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal),
            verifier: new BoardFillAssessmentTestFixture.Verifier((premise, head, _) =>
            {
                Assert.Equal(Repository.Head, head);
                Assert.Equal(1, BoardFillVerifierContract.BulletCount(premise));
                return Task.FromResult(new BoardFillPremiseVerification("complete", 1,
                    [new(1, "verified", evidence)]));
            }),
            filing: new(intake, () => new(0, new HashSet<string>()), () => Repository.Head, (_, _) => []),
            mainHead: () => Repository.Head);
        try
        {
            var readiness = defaults._readiness(tickKernel, [landed, activeItem]);
            Assert.True(readiness(landed).Eligible);
            Assert.Equal(new BacklogReadiness(false, false, " [Blocked: source already claimed or unresolved]"),
                readiness(activeItem));

            host.ServiceTick(tickKernel);
            Assert.NotNull(host.CurrentRound);
            await PanelTestHarness.Signal(host.CurrentRound!, "reselected Author round completed");
            host.ServiceTick(tickKernel);
            var round = Assert.Single(store.ReadAll());
            Assert.Equal(fixture.Item.Id, round.BacklogItemId);
            Assert.Equal(1, calls);
            if (stale)
            {
                Assert.Equal("stale", round.Outcome);
                var retired = (await fixture.Store.GetByExactIdAsync(fixture.Item.Id))!;
                Assert.Equal(BacklogItemStatus.Done, retired.Status);
                Assert.Contains(retired.Notes, note => note.Text.Contains(reason, StringComparison.Ordinal) &&
                    note.Text.Contains(evidence, StringComparison.Ordinal));
                Assert.Equal(1, fakeRepository.AncestryChecks);
                Assert.Empty(intake.Requests);
                Assert.Null(host.CurrentFiling);
            }
            else
            {
                Assert.Equal("draft", round.Outcome);
                Assert.True(round.Assessment!.Fileable, string.Join(", ", round.Assessment.FailingReasons));
                Assert.NotNull(host.CurrentFiling);
                await PanelTestHarness.Signal(host.CurrentFiling!, "next slice filing completed");
                host.ServiceTick(tickKernel);
                var request = Assert.Single(intake.Requests);
                Assert.Equal(fixture.Item.Id, request.BacklogItemId);
                Assert.Equal("slice", request.Coverage);
                Assert.Equal("slice", request.Arguments[6]);
                Assert.Single(intake.Goals);
                Assert.Equal("filed", Assert.Single(Assert.Single(store.ReadAll()).Filings!).Result);
                Assert.Equal(BacklogItemStatus.Open, (await fixture.Store.GetByExactIdAsync(fixture.Item.Id))!.Status);
            }
        }
        finally { host.Stop(); defaults.Stop(); }
    }

    private sealed class Repository : IAuthorBriefDraftRepository
    {
        internal const string Head = CliAuthorDraftCommandTests.Fixture.MainSha;
        internal int AncestryChecks { get; private set; }
        public string ResolveMainHead() => Head;
        public int? TrackedLineCount(string sha, string path) =>
            sha == Head && path == "docs/role-capability-matrix.md" ? 100 : null;
        public bool IsAncestorOfMain(string candidate, string mainHead)
        {
            Assert.Equal(Head, candidate);
            Assert.Equal(Head, mainHead);
            AncestryChecks++;
            return true;
        }
    }
}

using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each integration case owns its dispatch artifacts, repository and stores.
public sealed class SoloRepairBriefAmendmentTests : WorkerDispatchTestSupport
{
    private const string Identity = "Sample.Tests.SoloTests.Fails(value: 1)";
    private const string Check = "solo tests";
    private const string Baseline = "baseline-revision";
    private const string Request = "Sample.Tests: FullyQualifiedName~Sample.Tests.SoloTests.Fails";
    private const string ReviewerOwnership = "Reviewer owns; Reviewer executes.";

    [Fact]
    public void Build_DeclaresFourOwnedCriteria()
    {
        var brief = SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, []);

        Assert.StartsWith(
            "Repair baseline test failure Sample.Tests.SoloTests.Fails(value: 1) in solo tests on revision baseline-revision. " +
            "Reproduce using Sample.Tests: FullyQualifiedName~Sample.Tests.SoloTests.Fails and make the original exact case pass on the integration branch.\n\n" +
            "## Acceptance criteria\n", brief, StringComparison.Ordinal);
        var criteria = AcceptanceCriteriaParser.ParseDeclared(brief);
        string[] owners =
        [
            "Developer owns; Acceptance executes.",
            "Developer owns; Acceptance executes.",
            ReviewerOwnership,
            "Developer owns; Acceptance executes."
        ];
        Assert.Equal(owners.Length, criteria.Count);
        for (var i = 0; i < owners.Length; i++)
        {
            Assert.EndsWith(owners[i], criteria[i], StringComparison.Ordinal);
            Assert.Equal(owners[i], AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(criteria[i]));
        }
    }

    [Fact]
    public void Build_CitesAttributionReceiptInCriterionOne()
    {
        var brief = SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, "attempt-42",
            [new("logs/first.trx", "hash-one"), new("logs/second.txt", "hash-two")]);
        var first = AcceptanceCriteriaParser.ParseDeclared(brief)[0];

        Assert.Contains($"attribution attempt attempt-42 on main revision {Baseline} (the merge base)", first, StringComparison.Ordinal);
        Assert.Contains("logs/first.trx (SHA-256 hash-one); logs/second.txt (SHA-256 hash-two)", first, StringComparison.Ordinal);
        Assert.Contains($"confirms that the cited receipt matches the failing identity {Identity}", first, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_WithoutReceiptArtifactsRequestsReproductionOutput()
    {
        SoloAcceptanceArtifact[] artifacts = [new("logs/result.trx", "result-hash")];
        foreach (var brief in new[]
        {
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, "attempt-42", null),
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, "attempt-42", []),
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, artifacts),
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, "", artifacts),
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, "  ", artifacts)
        })
        {
            var first = AcceptanceCriteriaParser.ParseDeclared(brief)[0];
            Assert.Contains("No receipt artifacts were recorded", first, StringComparison.Ordinal);
            Assert.Contains($"The Developer attaches reproduction output from request {Request}", first, StringComparison.Ordinal);
            Assert.DoesNotContain("attempt-42", first, StringComparison.Ordinal);
            Assert.DoesNotContain(artifacts[0].Path, first, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Build_ReproductionCriterionNeverAssignsReviewerExecution()
    {
        foreach (var brief in new[]
        {
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, "attempt-42", [new("result.trx", "hash")]),
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [])
        })
        {
            var criteria = AcceptanceCriteriaParser.ParseDeclared(brief);
            Assert.Equal(4, criteria.Count);
            Assert.EndsWith("Developer owns; Acceptance executes.", criteria[0], StringComparison.Ordinal);
            Assert.Equal("Developer owns; Acceptance executes.", AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(criteria[0]));
            foreach (var criterion in criteria.Where(text => text.Contains("reproduc", StringComparison.OrdinalIgnoreCase)))
            {
                Assert.DoesNotContain("Reviewer executes", AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(criterion),
                    StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void TypedAccept_CriterionThreeWithoutOwnerSentenceIsRejected()
    {
        const string proposed = "Preserve every original assertion in the failing case, including the expected values and the scope of the test, " +
            "unless the brief documents a deliberate contract change and describes what the replacement assertions must prove.";
        const string note = "Accept the Planner's clarification of the original assertions.";
        var objective = SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, []);
        var original = AcceptanceCriteriaParser.ParseDeclared(objective);
        var root = CreateTempDirectory();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var planner = new TaskSpec(TaskId.New(), "Plan the baseline repair.", AgentRole.Planner);
            var goal = kernel.CreateGoal(objective, [planner, new TaskSpec(TaskId.New(), "Implement the repair.", AgentRole.Developer)]);
            kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Preserve the behavior of the original case.", original,
                VerificationClass.TestVerifiable, [], []));
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            Assert.Equal(1, goal.AuthoritativeBrief.Version);

            var request = RaisePlannerAmendment(kernel, goal, planner, root, proposed);
            Assert.Equal(HumanWaitKind.PlannerBriefAmendment, request.Kind);
            Assert.Equal(3, request.Amendment!.CriterionIndex);
            Assert.Equal(proposed, request.Amendment.ProposedText);

            var error = Assert.Throws<PlannerBriefAmendmentAcceptRejectedException>(() =>
                kernel.SubmitHumanInput(request.Id, note, amendmentDisposition: PlannerBriefAmendmentDisposition.Accept));

            Assert.Contains("has no owner sentence", error.Message, StringComparison.Ordinal);
            Assert.Contains("Criterion 3 unchanged; Scope adds `path`", error.Message, StringComparison.Ordinal);
            var brief = kernel.GetGoal(goal.Id).AuthoritativeBrief;
            Assert.Equal(1, brief.Version);
            Assert.Equal(objective, brief.Text);
            Assert.False(request.IsCompleted);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TryAdvance_PassesBuiltBriefToRepairIntake()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.ReplaceProof(proof => proof with { Checks = proof.Checks.Select(check => check with { Artifacts = [] }).ToArray() });
        fixture.Record(fixture.Summary);
        var original = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        fixture.Git("commit", "--allow-empty", "-m", "Move only the candidate");
        fixture.Context = fixture.Context with { CandidateSha = fixture.Git("rev-parse", "HEAD") };
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root)
        {
            Finding = original,
            AttributionCandidatePass = false,
            AttributionBaselinePass = false
        };
        var intake = new RecordingRepairIntake(new CliSoloBaselineRepairIntake(workspace));
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(fixture.Context.CandidateSha, fixture.Context.MainSha), _ => fixture.Context,
            () => throw new InvalidOperationException("The inherited failure must use repair intake."),
            _ => new(true, false, false, false, false, false),
            (_, _, message, _) => throw new InvalidOperationException(message),
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory),
            repairIntake: intake, readSuspectLandings: _ => []);

        var goal = fixture.Goal;
        var prefix = goal.Id.Value[..8];
        coordinator.TryAdvance(goal, prefix, ConductorAutonomyPolicy.Permissive);
        coordinator.TryAdvance(goal, prefix, ConductorAutonomyPolicy.Permissive);

        var objective = Assert.Single(intake.Objectives);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var finding = Assert.Single(store.ReadFindings(goal.Id.Value).Where(row => row.Inherited));
        Assert.Equal(SoloBaselineRepairBrief.Build(finding.Identity, finding.Check, finding.Baseline, finding.Request,
            finding.Attempt, finding.BaselineArtifacts), objective);
        Assert.Equal(4, AcceptanceCriteriaParser.ParseDeclared(objective).Count);
        var group = Assert.IsType<SoloRepairGroup>(store.ReadGroup(finding.GroupKey));
        Assert.Equal(objective, JsonSerializer.Deserialize<GoalCreationOperatorIntentPayload>(group.IntakePayload, OperatorIntentJson.Options)?.Objective);
    }

    [Fact]
    public void Build_NamesCoFailuresInOrderAndPreservesOwners()
    {
        var brief = SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [],
            ["Z.Last", Identity, "A.First", "A.First"]);
        const string names = Identity + ", A.First and Z.Last";
        Assert.StartsWith($"Repair baseline test failures {names} in {Check} on revision {Baseline}.", brief, StringComparison.Ordinal);
        var criteria = AcceptanceCriteriaParser.ParseDeclared(brief);
        Assert.Equal(4, criteria.Count);
        Assert.Contains($"The original exact cases {names} pass on the integration branch.", criteria[1], StringComparison.Ordinal);
        Assert.Contains($"post-fix results for {names}.", criteria[3], StringComparison.Ordinal);
        var single = SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, []);
        Assert.Equal(AcceptanceCriteriaParser.ParseDeclared(single)[2], criteria[2]);
        const string developer = "Developer owns; Acceptance executes.";
        Assert.Equal(new[] { developer, developer, ReviewerOwnership, developer },
            criteria.Select(criterion => AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(criterion)).ToArray());
    }

    private const string ExactText = $"Repair baseline test failure {Identity} in {Check} on revision {Baseline}. " +
        $"Reproduce using {Request} and make the original exact case pass on the integration branch.\n\n" +
        "## Acceptance criteria\n" +
        $"1. No receipt artifacts were recorded for {Identity} on revision {Baseline}. " +
        $"The Developer attaches reproduction output from request {Request}. Developer owns; Acceptance executes.\n" +
        $"2. The original exact case {Identity} passes on the integration branch. Developer owns; Acceptance executes.\n" +
        $"3. Preserve the original assertions of {Identity} unless the brief states a deliberate contract change. Reviewer owns; Reviewer executes.\n" +
        $"4. The Developer reports the reproduction and post-fix results for {Identity}. Developer owns; Acceptance executes.";

    [Fact]
    public void Build_NullOrEmptyCoFailuresPreserveExactText()
    {
        const string expected = ExactText;
        Assert.Equal(expected, SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null));
        Assert.Equal(expected, SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], []));
        Assert.Equal(expected, SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null, null));
        Assert.Equal(expected, SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null, []));
        Assert.Equal(expected + LandingSection,
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null, Landings));
    }

    private static readonly SoloRepairSuspectLanding[] Landings =
    [
        new(new string('a', 40), "Change parser\r\ncontract"),
        new(new string('b', 40), "Add cases")
    ];

    private const string LandingSection = "\n\n## Suspect landings\n" +
        "These landings on main touched code the failing tests exercise; for each landing, " +
        "the Developer and Reviewer decide whether the test or the shipped code should change.\n" +
        "- aaaaaaaaaaaa Change parser contract\n- bbbbbbbbbbbb Add cases";

    private const string TestFile = "tests/Sample.Tests/SoloTests.cs";
    private const string OtherFile = "tests/Sample.Tests/OtherTests.cs";
    private const string Restriction = "The Developer edits only those files and the code they exercise.";

    [Fact]
    public void Build_FailingTestFilesAppendOrdinalScopeAfterSuspectLandings()
    {
        string[] files = [TestFile, OtherFile, TestFile, "tests/Sample.Tests/another.cs"];
        const string scope = "\n\n## Scope\n- `tests/Sample.Tests/OtherTests.cs`\n- `tests/Sample.Tests/SoloTests.cs`\n" +
            "- `tests/Sample.Tests/another.cs`\n" + Restriction;
        Assert.Equal(ExactText + LandingSection + scope,
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null, Landings, files));
        Assert.Equal(ExactText + scope,
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], failingTestFiles: files));
    }

    [Fact]
    public void Build_NullOrEmptyFailingTestFilesPreserveExactText()
    {
        Assert.Equal(ExactText, SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null, null, null));
        Assert.Equal(ExactText, SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], [], [], []));
        Assert.Equal(ExactText + LandingSection,
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null, Landings, []));
    }

    [Fact]
    public void FailingTestFiles_ResolvesPrimaryAndCoFailingIdentitiesToTheirOwnFiles()
    {
        var scan = new SoloRepairTestSourceScan(true,
            [new("Sample.Tests.SoloTests", [TestFile], ""), new("Sample.Tests.OtherTests", [OtherFile], "")], []);
        const string other = "Sample.Tests.OtherTests.Long";
        Assert.Equal(new[] { TestFile }, SoloRepairFailingTestFiles.Resolve(scan, Identity));
        Assert.Equal(new[] { OtherFile }, SoloRepairFailingTestFiles.Resolve(scan, "missing", [other]));
        Assert.Equal(new[] { OtherFile, TestFile },
            SoloRepairFailingTestFiles.Resolve(scan, Identity, [other, Identity, "missing"]));
    }

    [Fact]
    public void FailingTestFiles_UnusableScanOrIdentityResolvesNothing()
    {
        var scan = new SoloRepairTestSourceScan(true,
        [
            new("Sample.Tests.SoloTests", [TestFile], ""),
            new("Sample.Tests.Dup", [TestFile], ""),
            new("Sample.Tests.Dup", [OtherFile], ""),
            new("Sample.Tests.Empty", [], "")
        ], []);
        Assert.Empty(SoloRepairFailingTestFiles.Resolve(scan with { Complete = false }, Identity, [Identity]));
        foreach (var identity in new[] { "Sample.Tests.Missing.Fails", "Sample.Tests.Dup.Fails", "Sample.Tests.Empty.Fails",
            "Fails", "Sample.Tests.SoloTests.Fails(x).Next", "Sample.Tests.solotests.Fails" })
            Assert.Empty(SoloRepairFailingTestFiles.Resolve(scan, identity));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Build_ScopePreservesFourCriteriaAndOwners(bool receipt, bool landings)
    {
        SoloAcceptanceArtifact[] artifacts = receipt ? [new("result.trx", "hash")] : [];
        string Build(IReadOnlyList<string>? files) => SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request,
            receipt ? "attempt-42" : null, artifacts, null, landings ? Landings : null, files);

        var original = AcceptanceCriteriaParser.ParseDeclared(Build(null));
        var scoped = Build([TestFile]);
        Assert.EndsWith("## Scope\n- `" + TestFile + "`\n" + Restriction, scoped, StringComparison.Ordinal);
        var criteria = AcceptanceCriteriaParser.ParseDeclared(scoped);
        Assert.Equal(4, criteria.Count);
        Assert.Equal(original.ToArray(), criteria.ToArray());
        for (var i = 0; i < criteria.Count; i++)
        {
            var owner = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(criteria[i]);
            Assert.Equal(AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(original[i]), owner);
            if (criteria[i].Contains("reproduc", StringComparison.OrdinalIgnoreCase))
                Assert.Equal("Developer owns; Acceptance executes.", owner);
        }
    }

    [Fact]
    public void Build_SuspectLandingsPreserveCriteriaAndOwners()
    {
        var original = AcceptanceCriteriaParser.ParseDeclared(
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, []));
        var criteria = AcceptanceCriteriaParser.ParseDeclared(
            SoloBaselineRepairBrief.Build(Identity, Check, Baseline, Request, null, [], null, Landings));
        Assert.Equal(4, criteria.Count);
        Assert.Equal(original.ToArray(), criteria.ToArray());
        for (var i = 0; i < criteria.Count; i++)
        {
            var owner = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(criteria[i]);
            Assert.Equal(AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(original[i]), owner);
            if (criteria[i].Contains("reproduc", StringComparison.OrdinalIgnoreCase))
                Assert.DoesNotContain("Reviewer executes", owner, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Read_ReportsNewestTwentyMatchingFirstParentLandingsThroughBaseline()
    {
        var root = CreateTempDirectory();
        try
        {
            var repo = new FixtureRepositoryWriter(root);
            repo.Initialize();
            var author = new FixtureRepositoryWriter.Identity("Tester", "test@example.org", DateTimeOffset.UnixEpoch.AddDays(1));
            const string project = "tests/T/T.csproj";
            var files = new Dictionary<string, byte[]>
            {
                [project] = "<Project><ItemGroup><ProjectReference Include='..\\..\\src\\Lib\\Lib.csproj' /></ItemGroup></Project>"u8.ToArray(),
                ["src/Lib/Lib.csproj"] = "<Project />"u8.ToArray()
            };
            var first = repo.WriteSnapshot(files, [], "Add projects", author);
            files["other/readme"] = [1];
            var unrelated = repo.WriteSnapshot(files, [first], "Other change", author);
            files["src/Lib/File.cs"] = [2];
            var baseline = repo.WriteSnapshot(files, [unrelated], "Update library", author);
            files["src/Lib/File.cs"] = [3];
            var side = repo.WriteSnapshot(files, [baseline], "Side branch", author);
            var merge = repo.WriteSnapshot(files, [baseline, side], "Merge library fix", author);
            var tip = merge;
            for (byte i = 0; i < 25; i++)
            {
                files["tests/T/Test.cs"] = [i];
                tip = repo.WriteSnapshot(files, [tip], $"Test {i}", author);
            }
            repo.SelectTip("main", tip);

            var matches = SoloRepairSuspectLandings.Read(root, project, baseline);
            Assert.Collection(matches,
                item => Assert.Equal(new SoloRepairSuspectLanding(baseline, "Update library"), item),
                item => Assert.Equal(new SoloRepairSuspectLanding(first, "Add projects"), item));
            Assert.Equal(new[] { merge, baseline, first },
                SoloRepairSuspectLandings.Read(root, project, merge).Select(item => item.Revision).ToArray());
            var recent = SoloRepairSuspectLandings.Read(root, project, tip);
            Assert.Equal(20, recent.Count);
            Assert.Equal(tip, recent[0].Revision);
            Assert.Equal("Test 5", recent[^1].Subject);
            Assert.Empty(SoloRepairSuspectLandings.Read(root, "tests/T/Missing.csproj", baseline));
            Assert.Empty(SoloRepairSuspectLandings.Read(root, project, "main"));
            Assert.Empty(SoloRepairSuspectLandings.Read(root, project, baseline[..12]));
            Assert.Empty(SoloRepairSuspectLandings.Read(root, project, new string('f', 40)));
        }
        finally
        {
            // Git objects are read-only on Windows and block recursive deletion.
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TryAdvance_PassesSuppliedSuspectLandingsToRepairIntake()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var intake = new RecordingRepairIntake(new CliSoloBaselineRepairIntake(workspace));
        var reads = 0;
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            _ => new(fixture.Context.CandidateSha, fixture.Context.MainSha), _ => fixture.Context,
            () => throw new InvalidOperationException("The inherited failure must use repair intake."),
            _ => new(true, false, false, false, false, false),
            (_, _, message, _) => throw new InvalidOperationException(message),
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory),
            repairIntake: intake, readSuspectLandings: _ =>
            {
                reads++;
                return Landings;
            });

        var goal = fixture.Goal;
        coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);
        Assert.Equal(1, reads);
        var objective = Assert.Single(intake.Objectives);
        Assert.EndsWith(LandingSection, objective, StringComparison.Ordinal);
        Assert.Equal(4, AcceptanceCriteriaParser.ParseDeclared(objective).Count);
    }

    [Fact]
    public async Task TryAdvance_ScopeNamesFailingTestFilesFromInjectedBaselineScan()
    {
        var (objective, baseline, reads) = await ReserveWithScan(_ =>
            new SoloRepairTestSourceScan(true, [new("Sample.Tests.SoloTests", [TestFile], "")], ["tests/Sample.Tests"]));

        Assert.Equal(new[] { baseline }, reads);
        Assert.EndsWith("\n\n## Scope\n- `" + TestFile + "`\n" + Restriction, objective, StringComparison.Ordinal);
        Assert.Equal(4, AcceptanceCriteriaParser.ParseDeclared(objective).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryAdvance_UnusableTestSourceScanOmitsScopeAndStillReservesRepair(bool throws)
    {
        var (objective, baseline, reads) = await ReserveWithScan(_ => throws
            ? throw new InvalidOperationException("Scan failed")
            : SoloRepairTestSourceScan.Unknown("unavailable"));

        Assert.Equal(new[] { baseline }, reads);
        Assert.DoesNotContain("## Scope", objective, StringComparison.Ordinal);
        Assert.Equal(4, AcceptanceCriteriaParser.ParseDeclared(objective).Count);
    }

    private static async Task<(string Objective, string Baseline, List<string> Reads)> ReserveWithScan(
        Func<string, SoloRepairTestSourceScan> scan)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var intake = new RecordingRepairIntake(new CliSoloBaselineRepairIntake(workspace));
        var reads = new List<string>();
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            _ => new(fixture.Context.CandidateSha, fixture.Context.MainSha), _ => fixture.Context,
            () => throw new InvalidOperationException("The inherited failure must use repair intake."),
            _ => new(true, false, false, false, false, false),
            (_, _, message, _) => throw new InvalidOperationException(message),
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory),
            repairIntake: intake, readSuspectLandings: _ => [], readTestSources: (_, revision) =>
            {
                reads.Add(revision);
                return scan(revision);
            });

        var goal = fixture.Goal;
        coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var finding = Assert.Single(store.ReadFindings(goal.Id.Value).Where(row => row.Inherited));
        Assert.Equal(fixture.Context.MainSha, finding.Baseline);
        var group = Assert.IsType<SoloRepairGroup>(store.ReadGroup(finding.GroupKey));
        var objective = Assert.Single(intake.Objectives);
        Assert.Equal(objective, JsonSerializer.Deserialize<GoalCreationOperatorIntentPayload>(group.IntakePayload, OperatorIntentJson.Options)?.Objective);
        return (objective, finding.Baseline, reads);
    }

    [Fact]
    public async Task TryAdvance_OnlyIncludesInheritedFailuresFromTheSameCheckAndAttempt()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true);
        fixture.Record(fixture.Summary);
        var findings = SoloRepairEvidenceTests.Read(fixture).Findings;
        Assert.Equal(2, findings.Count);
        Assert.All(findings, row => Assert.True(row.Inherited));
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var goal = fixture.Goal;
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        // Retained proof validation resolves the candidate check by name before intake.
        fixture.ReplaceProof(proof =>
        {
            var lane = Assert.Single(proof.Checks);
            return proof with { Checks = [lane, lane with { Check = lane.Check with { Name = "another check" } }] };
        });
        var proof = fixture.Summary.SoloFailureReceipt!.Evidence;
        var first = findings[0] with { Proof = proof };
        store.Retain(goal.Id.Value,
        [
            first, findings[1] with { Proof = proof },
            first with { Check = "another check", Identity = "OtherLane" },
            first with { Identity = "PassedOnBaseline", Inherited = false, Reason = null }
        ]);
        var intake = new RecordingRepairIntake(new CliSoloBaselineRepairIntake(workspace));
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            _ => new(fixture.Context.CandidateSha, fixture.Context.MainSha), _ => fixture.Context,
            () => throw new InvalidOperationException("The inherited failure must use repair intake."),
            _ => new(true, false, false, false, false, false),
            (_, _, message, _) => throw new InvalidOperationException(message),
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory),
            repairIntake: intake);

        coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);

        var objectives = intake.Objectives.Where(text => text.Contains($" in {Check} on revision ", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(objectives);
        Assert.All(objectives, objective =>
        {
            Assert.Contains(SoloAttributedFailureRouteFixture.First, objective, StringComparison.Ordinal);
            Assert.Contains(SoloAttributedFailureRouteFixture.Long, objective, StringComparison.Ordinal);
            Assert.DoesNotContain("OtherLane", objective, StringComparison.Ordinal);
            Assert.DoesNotContain("PassedOnBaseline", objective, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task TryAdvance_WaitsForPendingSiblingOnMovedMainBeforeReservingBrief()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true);
        fixture.ReplaceProof(proof => proof with { Checks = proof.Checks.Select(check => check with { Artifacts = [] }).ToArray() });
        fixture.Record(fixture.Summary);
        var findings = SoloRepairEvidenceTests.Read(fixture).Findings;
        Assert.Equal(2, findings.Count);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var goal = fixture.Goal;
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(goal.Id.Value, findings);
        var rows = store.ReadFindings(goal.Id.Value);
        Assert.All(rows, row => Assert.False(row.Inherited));

        fixture.Git("branch", "-f", "main", "HEAD");
        fixture.Git("commit", "--allow-empty", "-m", "Advance candidate above moved main");
        var main = fixture.Git("rev-parse", "main");
        var candidate = fixture.Git("rev-parse", "HEAD");
        Assert.NotEqual(rows[1].Main, main);
        fixture.Context = fixture.Context with { CandidateSha = candidate, MainSha = main };
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root)
        {
            Finding = rows[0], AttributionBaselinePass = false
        };
        var intake = new RecordingRepairIntake(new CliSoloBaselineRepairIntake(workspace));
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(candidate, main), _ => fixture.Context,
            () => throw new InvalidOperationException("The inherited failure must use repair intake."),
            _ => new(true, false, false, false, false, false),
            (_, _, message, _) => throw new InvalidOperationException(message),
            (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory),
            repairIntake: intake);

        // Hold the second check's execution mutex on another thread for exactly one pass.
        var key = store.ResolveAttributionRequest(goal.Id.Value, rows[1], candidate, main).Key;
        using var release = new ManualResetEventSlim();
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = Task.Run(() =>
        {
            using var mutex = SoloRepairCheckRunner.OpenOwnership(workspace.SqliteStatePath, key);
            var held = SoloRepairCheckRunner.TryTakeOwnership(mutex);
            acquired.SetResult(held);
            if (!held) return;
            try { release.Wait(); }
            finally { mutex.ReleaseMutex(); }
        });
        try
        {
            Assert.True(await acquired.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);
            Assert.Single(verifier.FocusedRuns);
            Assert.Single(store.ReadFindings(goal.Id.Value), row => row.Inherited && row.Main == main);
            Assert.Empty(intake.Objectives);
        }
        finally
        {
            release.Set();
            await owner;
        }

        verifier.Finding = rows[1];
        coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive);
        Assert.NotEmpty(intake.Objectives);
        Assert.All(intake.Objectives, objective =>
        {
            Assert.Contains(rows[0].Identity, objective, StringComparison.Ordinal);
            Assert.Contains(rows[1].Identity, objective, StringComparison.Ordinal);
        });
    }

    private static HumanInputRequest RaisePlannerAmendment(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec planner, string root, string proposed)
    {
        var stdout = Path.Combine(root, "planner.out.log");
        var stderr = Path.Combine(root, "planner.err.log");
        var exit = Path.Combine(root, "planner.exit.txt");
        var plan = PlannerContractPlanFixture().Replace(PlannerContractAcceptanceMappingBody,
            """
            1. disposition=planned; plan=reproduce the baseline failure
            2. disposition=planned; plan=verify the original case passes
            3. disposition=planned; plan=obtain a ruling on the assertion contract
            4. disposition=planned; plan=report the results
            """, StringComparison.Ordinal);
        var amendment = JsonSerializer.Serialize(new
        {
            criterion_index = 3,
            defect = "The assertions to preserve need clarification.",
            evidence = "seed.txt:1",
            proposed_text = proposed
        });
        File.WriteAllText(stdout, plan + Environment.NewLine +
            $"PLANNER_BRIEF_AMENDMENT: {amendment}" + Environment.NewLine +
            WorkerResultBlock("none", "source inspection", "not-run - Planner role", commit: "none"));
        File.WriteAllText(stderr, string.Empty);
        File.WriteAllText(exit, "0");
        var now = DateTimeOffset.UtcNow;
        kernel.RecordTaskDispatch(goal.Id, planner.Id, new TaskDispatchRecord("planner-worker", "planner.exe", root, now));
        kernel.RecordTaskProcessStarted(goal.Id, planner.Id,
            new TaskProcessRecord(4242, "planner.exe", root, stdout, stderr, exit, now, null, null));
        new BackgroundDispatchRunner(isStillRunning: _ => false).RefreshLatestProcess(kernel, goal.Id, planner.Id);
        return Assert.Single(kernel.GetPendingHumanInput(goal.Id));
    }

    private sealed class RecordingRepairIntake(ISoloBaselineRepairIntake inner) : ISoloBaselineRepairIntake
    {
        internal List<string> Objectives { get; } = [];

        public GoalCreationOperatorIntentPayload PrepareRepair(string requestKey, string objective, string epicId)
        {
            Objectives.Add(objective);
            return inner.PrepareRepair(requestKey, objective, epicId);
        }

        public void ApplyReservedRepair(AgentOrchestratorKernel kernel, GoalCreationOperatorIntentPayload payload) =>
            inner.ApplyReservedRepair(kernel, payload);
    }
}

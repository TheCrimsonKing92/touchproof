using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Text;
using System.Text.Json;

// Parallel-safe: each case owns its workspace and package inputs.
public sealed class DeveloperReducedPackageTests : WorkerDispatchTestSupport
{
    private const string Guidance = "context/AGENTS.md";
    private const string Survey = "context/source-survey.md";
    private const string PriorTaskEvidence = "context/prior-task-evidence.md";
    private const string Timeline = "goal/timeline.json";
    private const string PlannerPlan = "context/planner-plan.md";
    private const string RefinedSpecIdentity = "goal/refined-spec.json";
    private const string CurrentBrief = "brief/current.md";
    private const string PriorGoalEvidence = "context/prior-goal-evidence.md";
    private const string Manifest = "context/manifest.v1.json";
    private const string TimelineSentinel = "timeline-body-sentinel";
    private static readonly DateTimeOffset RecordedAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] MovedIdentities = [Guidance, Survey, PriorTaskEvidence, Timeline];

    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Developer, Guidance, true, true)]
    [Xunit.InlineData(AgentRole.Developer, Survey, true, true)]
    [Xunit.InlineData(AgentRole.Developer, PriorTaskEvidence, true, true)]
    [Xunit.InlineData(AgentRole.Developer, Timeline, true, true)]
    [Xunit.InlineData(AgentRole.Developer, Guidance, false, false)]
    [Xunit.InlineData(AgentRole.Planner, Guidance, true, false)]
    [Xunit.InlineData(AgentRole.Tester, Guidance, true, false)]
    [Xunit.InlineData(AgentRole.Reviewer, Guidance, true, false)]
    [Xunit.InlineData(AgentRole.Researcher, Guidance, true, false)]
    [Xunit.InlineData(AgentRole.Ideation, Guidance, true, false)]
    [Xunit.InlineData(AgentRole.Developer, "context/agents.md", true, false)]
    [Xunit.InlineData(AgentRole.Developer, "goal/timeline.json.bak", true, false)]
    [Xunit.InlineData(AgentRole.Developer, PriorGoalEvidence, true, false)]
    [Xunit.InlineData(AgentRole.Developer, PlannerPlan, true, false)]
    [Xunit.InlineData(AgentRole.Developer, RefinedSpecIdentity, true, false)]
    [Xunit.InlineData(AgentRole.Developer, CurrentBrief, true, false)]
    public void PolicyRequiresEnabledDeveloperAndExactIdentity(
        AgentRole role, string identity, bool enabled, bool expected) =>
        Assert.Equal(expected, DeveloperReducedPackagePolicy.Applies(role, identity, enabled));

    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Developer, false, ContextDeliveryMode.MandatoryFile, AgentCatalog.OpenAiSolSubscriptionModelAlias)]
    [Xunit.InlineData(AgentRole.Developer, true, ContextDeliveryMode.OnDemandFile, "another-codex-model")]
    [Xunit.InlineData(AgentRole.Planner, true, ContextDeliveryMode.MandatoryFile, AgentCatalog.OpenAiSolSubscriptionModelAlias)]
    public void PrepareTaskForwardsOptInToTheRecordedPackage(
        AgentRole role, bool enabled, ContextDeliveryMode expectedMode, string modelName)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Preserve complete context.", role);
            var goal = kernel.CreateGoal("Preserve complete context.", [task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            Directory.CreateDirectory(Path.Combine(root, "docs"));
            File.WriteAllText(Path.Combine(root, "docs", "worker-policy.md"), "WORKER_POLICY_SENTINEL");
            File.WriteAllText(Path.Combine(root, "AGENTS.md"), "ROOT_AGENTS_SENTINEL");
            var prepared = WorkerProfileDispatcher.PrepareTask(kernel, goal, task,
                WorkerProfileCatalog.Default().GetRequired("codex-cli"),
                Path.Combine(root, "prompts"), root, RecordedAt,
                variables: new Dictionary<string, string?>
                {
                    ["subscriptionModelName"] = modelName,
                    ["subscriptionReasoningEffort"] = "high"
                },
                providerName: "OpenAI", modelName: modelName,
                integrationBranch: "main", reducedDeveloperPackage: enabled);

            var receipt = Assert.IsType<WorkerContextPackageReceipt>(prepared.Task.LastDispatch?.ContextPackageReceipt);
            Assert.Equal(enabled, receipt.ReducedDeveloperPackage);
            Assert.Equal(expectedMode, Section(receipt, Timeline).DeliveryMode);
            var policy = Section(receipt, "policy/worker-policy.md");
            Assert.Equal(ContextDeliveryMode.InlineFull, policy.DeliveryMode);
            Assert.DoesNotContain(receipt.Sections, section => section.LogicalIdentity == Guidance);

            File.Delete(prepared.PromptPath);
            WorkerProfileDispatcher.RestorePreparedContextIfMissing(kernel, goal, prepared.Task, "main");

            Assert.True(File.Exists(prepared.PromptPath));
            var restored = Assert.IsType<WorkerContextPackageReceipt>(prepared.Task.LastDispatch?.ContextPackageReceipt);
            Assert.Equal(enabled, restored.ReducedDeveloperPackage);
            Assert.Equal(expectedMode, Section(restored, Timeline).DeliveryMode);
            var restoredPolicy = Section(restored, "policy/worker-policy.md");
            Assert.Equal(policy.ContentHash, restoredPolicy.ContentHash);
            Assert.Equal(ContextDeliveryMode.InlineFull, restoredPolicy.DeliveryMode);
            Assert.DoesNotContain(restored.Sections, section => section.LogicalIdentity == Guidance);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void ReceiptJson_RoundTripsRequestedValue(bool enabled)
    {
        var usage = ProviderUsageValue.Unknown("fixture");
        var receipt = new WorkerContextPackageReceipt("fixture", [], usage, usage, usage,
            ReducedDeveloperPackage: enabled);

        var restored = JsonSerializer.Deserialize<WorkerContextPackageReceipt>(JsonSerializer.Serialize(receipt));

        Assert.NotNull(restored);
        Assert.Equal(enabled, restored.ReducedDeveloperPackage);
    }

    [Xunit.Fact]
    public void ReceiptJson_LegacyPayloadDefaultsToFalse()
    {
        var usage = ProviderUsageValue.Unknown("fixture");
        var json = JsonSerializer.Serialize(new
        {
            SemanticPackageId = "legacy-fixture",
            Sections = Array.Empty<WorkerContextSectionReceipt>(),
            InputTokens = usage,
            CachedInputTokens = usage,
            OutputTokens = usage
        });

        var receipt = JsonSerializer.Deserialize<WorkerContextPackageReceipt>(json);

        Assert.NotNull(receipt);
        Assert.False(receipt.ReducedDeveloperPackage);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, false)]
    [Xunit.InlineData(false, true)]
    [Xunit.InlineData(true, false)]
    [Xunit.InlineData(true, true)]
    public void PolicySwitch_ControlsSingleDispatchAndConductorReadyStart(bool startReadyBatch, bool enabled)
    {
        var root = CreateSeededDispatchRepository();
        try
        {
            File.WriteAllText(Path.Combine(root, "AGENTS.md"), "Use the repository context for this fixture.");
            RunGit(root, ["add", "AGENTS.md"], RecordedAt);
            RunGit(root, ["commit", "-m", "Seed repository guidance"], RecordedAt);
            var workspace = InfrastructureTestSupport.CreateRefinedWorkspace(root);
            var prior = new TaskSpec(TaskId.New(), "Inspect the fixture.", AgentRole.Reviewer);
            var task = new TaskSpec(TaskId.New(), "Implement the scoped change.", AgentRole.Developer);
            var kernel = new AgentOrchestratorKernel();
            var goal = kernel.CreateGoal("Preserve complete context.", [prior, task]);
            InfrastructureTestSupport.MarkGoalRefined(kernel, goal);
            var catalog = AgentCatalog.Default();
            var agents = new[] { catalog.GetRequired(AgentRole.Developer), catalog.GetRequired(AgentRole.Reviewer) };
            kernel.ActivateGoal(goal.Id, agents);
            kernel.RecordTaskVerification(goal.Id, prior.Id,
                new TaskVerificationRecord("fixture review", root, 0, "Inspection complete.", "", RecordedAt));
            kernel.ReportTaskProgress(goal.Id, prior.Id, WorkTaskStatus.Completed, "Inspection complete.");
            var workingDirectory = GoalWorktrees.Ensure(root, goal.Id);
            var defaults = WorkerProfileCatalog.Default();
            // Isolate the switch from the profile's independent AGENTS.md auto-load optimization.
            var profiles = new WorkerProfileCatalog(defaults.Profiles
                .Select(profile => profile with { AutoLoadsRepositoryPolicy = false }).ToArray());
            var policy = ConductorAutonomyPolicy.Default with
            {
                Features = ConductorFeatureSwitches.Default with { ReducedDeveloperPackage = enabled }
            };
            var operations = new GoalDispatchOperations();
            if (startReadyBatch)
            {
                var stopAtCheckpoint = new InvalidOperationException("Prepared dispatch reached the process checkpoint.");
                var observed = Assert.Throws<InvalidOperationException>(() => operations.StartSubscriptionReadyTasks(
                    kernel, workspace, goal, agents, profiles, conductorPolicy: policy,
                    runner: new BackgroundDispatchRunner(disableProcessStart: true),
                    sandboxOptions: new WorkerSandboxOptions(false, WorkerSandboxOptions.DefaultAccount,
                        WorkerSandboxOptions.DefaultCredentialTarget),
                    commandExists: DispatcherProviderProbeFakes.ProviderCommandsPresent,
                    claudeAuthProbe: DispatcherProviderProbeFakes.SignedInClaudeCli,
                    checkpointBeforeWorkerStart: (_, goalId, taskId, phase) =>
                    {
                        Assert.Equal(goal.Id, goalId);
                        Assert.Equal(task.Id, taskId);
                        Assert.Equal(DispatchRecordCheckpointPhase.BeforeProcessStart, phase);
                        throw stopAtCheckpoint;
                    }));
                Assert.Same(stopAtCheckpoint, observed);
            }
            else
            {
                operations.SubscriptionDispatchTask(kernel, workspace, goal, task, agents, profiles,
                    conductorPolicy: policy);
            }

            var dispatch = Assert.IsType<TaskDispatchRecord>(kernel.GetTask(goal.Id, task.Id).LastDispatch);
            Assert.Equal(workingDirectory, dispatch.WorkingDirectory);
            var receipt = Assert.IsType<WorkerContextPackageReceipt>(dispatch.ContextPackageReceipt);
            Assert.Equal(enabled, receipt.ReducedDeveloperPackage);
            foreach (var identity in MovedIdentities)
            {
                var defaultMode = identity == Guidance ? ContextDeliveryMode.InlineFull : ContextDeliveryMode.MandatoryFile;
                var expectedMode = enabled ? ContextDeliveryMode.OnDemandFile : defaultMode;
                var section = Section(receipt, identity);
                Assert.Equal((identity, expectedMode), (section.LogicalIdentity, section.DeliveryMode));
            }
        }
        finally
        {
            Assert.True(GoalWorktrees.DeleteDirectoryWithRetry(root), $"Could not delete fixture repository '{root}'.");
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, false)]
    [Xunit.InlineData(true, false)]
    [Xunit.InlineData(false, true)]
    [Xunit.InlineData(true, true)]
    public void DefaultAndDisabledMatchTodayAndEnabledMovesFourSections(bool autoLoad, bool reviewHistory)
    {
        using var fixture = new Fixture(AgentRole.Developer, reviewHistory);
        var profile = autoLoad
            ? new WorkerProfile("codex-cli", "codex exec -c project_doc_max_bytes=65536",
                AutoLoadsRepositoryPolicy: true, RepositoryPolicyMaxBytes: 65_536)
            : null;
        var brief = fixture.Brief();
        var defaultPackage = WorkerProfileDispatcher.BuildContextPackage(
            fixture.Goal, fixture.Task, fixture.Root, fixture.ContextDirectory, brief, workerProfile: profile);
        var disabled = fixture.Build(brief, enabled: false, profile: profile);
        var enabled = fixture.Build(brief, enabled: true, profile: profile);
        AssertSameOutput(defaultPackage, disabled);

        var disabledReceipt = WorkerContextPackageBuilder.CreateReceipt(disabled);
        var enabledReceipt = WorkerContextPackageBuilder.CreateReceipt(enabled);
        Assert.Equal(autoLoad ? ContextDeliveryMode.OnDemandFile : ContextDeliveryMode.InlineFull,
            Section(disabledReceipt, Guidance).DeliveryMode);
        Assert.Equal(reviewHistory ? ContextDeliveryMode.OnDemandFile : ContextDeliveryMode.MandatoryFile,
            Section(disabledReceipt, Timeline).DeliveryMode);
        Assert.Equal(ContextDeliveryMode.MandatoryFile, Section(disabledReceipt, Survey).DeliveryMode);
        Assert.Equal(ContextDeliveryMode.MandatoryFile, Section(disabledReceipt, PriorTaskEvidence).DeliveryMode);
        Assert.All(MovedIdentities, identity =>
            Assert.Equal(ContextDeliveryMode.OnDemandFile, Section(enabledReceipt, identity).DeliveryMode));

        // The generated manifest inventories resident artifacts and therefore changes with their modes.
        Assert.Equal(ContextDeliveryMode.InlineFull, Section(enabledReceipt, Manifest).DeliveryMode);
        Assert.Equal(ContextDeliveryMode.InlineFull, Section(disabledReceipt, Manifest).DeliveryMode);
        Assert.Equal(JsonSerializer.Serialize(UnmovedSections(disabledReceipt)),
            JsonSerializer.Serialize(UnmovedSections(enabledReceipt)));
    }

    [Xunit.Fact]
    public void MovedSectionsRemainCompleteOnDisk()
    {
        using var fixture = new Fixture(AgentRole.Developer);
        fixture.AddTimeline(TimelineSentinel);
        var enabled = fixture.Build(fixture.Brief(), enabled: true);
        var rendered = WorkerContextPackageBuilder.Render(enabled);
        var receipt = WorkerContextPackageBuilder.CreateReceipt(enabled);

        foreach (var identity in MovedIdentities)
        {
            var section = Section(receipt, identity);
            Assert.Equal(ContextDeliveryMode.OnDemandFile, section.DeliveryMode);
            var relativePath = Assert.IsType<string>(section.MandatoryRelativePath);
            Assert.False(Path.IsPathRooted(relativePath));
            var filePath = Path.Combine(fixture.Root, relativePath);
            Assert.True(File.Exists(filePath), $"Missing on-demand file for {identity}: {filePath}");
            var actual = File.ReadAllBytes(filePath);
            var expected = identity == Timeline
                ? fixture.TimelineBytes()
                : File.ReadAllBytes(Path.Combine(fixture.ContextDirectory, RegistryPath(identity)));
            Assert.Equal(expected, actual);
            Assert.Equal(actual.Length, section.ByteCount);
            Assert.Equal(section.ContentHash, WorkerContextArtifact.Hash(actual));
            Assert.Contains($"ON-DEMAND ATTESTATION: identity={identity};", rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(identity == Timeline ? TimelineSentinel : RegistrySentinel(identity),
                rendered, StringComparison.Ordinal);
        }
    }

    [Xunit.Fact]
    public void MeasuredMedianFixtureCutsResidentBytesBelowSixtyPercent()
    {
        using var fixture = new Fixture(AgentRole.Developer);
        const int timelineBytes = 12_400;
        const int specBytes = 11_000;
        const int briefBytes = 10_900;

        // ASCII padding changes each UTF-8 serialization by exactly one byte per character.
        var note = TimelineSentinel;
        var probe = new ProgressEvent(fixture.Goal.Id, null, ProgressKind.TaskNote, note, RecordedAt);
        var baseTimeline = WorkerProfileDispatcher.SerializeSemanticTimeline([probe], fixture.Root, fixture.ContextDirectory);
        fixture.AddTimeline(note + new string('x', timelineBytes - baseTimeline.Length));
        var spec = new RefinedSpec("Contract", ["Criterion"], VerificationClass.TestVerifiable, [], []);
        fixture.Goal.SetRefinedSpec(spec with
        {
            AcceptanceCriteria = [spec.AcceptanceCriteria[0] + new string('x', specBytes - CurrentSpecificationProjection.SourceBytes(spec).Length)]
        }, RecordedAt);
        const string instruction = "Implement the change.";
        var baseBrief = Encoding.UTF8.GetByteCount(WorkerContextRenderer.CreateCurrentBrief(fixture.Brief(instruction)));
        var brief = fixture.Brief(instruction + new string('x', briefBytes - baseBrief));

        var disabled = WorkerContextPackageBuilder.CreateReceipt(fixture.Build(brief, enabled: false));
        var enabled = WorkerContextPackageBuilder.CreateReceipt(fixture.Build(brief, enabled: true));
        Assert.Equal(24_600, Section(disabled, Guidance).ByteCount);
        Assert.Equal(23_000, Section(disabled, Survey).ByteCount);
        Assert.Equal(20_900, Section(disabled, PriorTaskEvidence).ByteCount);
        Assert.Equal(14_300, Section(disabled, PlannerPlan).ByteCount);
        Assert.Equal(timelineBytes, Section(disabled, Timeline).ByteCount);
        Assert.Equal(specBytes, Section(disabled, RefinedSpecIdentity).ByteCount);
        Assert.Equal(briefBytes, Section(disabled, CurrentBrief).ByteCount);
        Assert.True(enabled.DeliveredArtifactBytes <= 0.60 * disabled.DeliveredArtifactBytes,
            $"Expected at most 60% resident bytes, got {enabled.DeliveredArtifactBytes} of {disabled.DeliveredArtifactBytes}.");
    }

    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Tester)]
    [Xunit.InlineData(AgentRole.Reviewer)]
    [Xunit.InlineData(AgentRole.Planner)]
    public void OtherRolesRenderIdenticalPackagesAndReceipts(AgentRole role)
    {
        using var fixture = new Fixture(role);
        fixture.AddProtectedSpecification();
        var brief = fixture.Brief();
        AssertSameOutput(fixture.Build(brief, enabled: false), fixture.Build(brief, enabled: true));
    }

    [Xunit.Fact]
    public void ProtectedDeveloperArtifactsKeepModesAndBytes()
    {
        using var fixture = new Fixture(AgentRole.Developer);
        fixture.AddProtectedSpecification();
        var brief = fixture.Brief();
        var disabled = WorkerContextPackageBuilder.CreateReceipt(fixture.Build(brief, enabled: false));
        var enabled = WorkerContextPackageBuilder.CreateReceipt(fixture.Build(brief, enabled: true));
        Assert.Equal(ContextDeliveryMode.OnDemandFile, Section(enabled, Timeline).DeliveryMode);

        var expectedModes = new (string Identity, ContextDeliveryMode Mode)[]
        {
            (PlannerPlan, ContextDeliveryMode.MandatoryFile),
            (PriorGoalEvidence, ContextDeliveryMode.MandatoryFile),
            (RefinedSpecIdentity, ContextDeliveryMode.OnDemandFile),
            ("goal/current-specification.json", ContextDeliveryMode.InlineFull),
            ("goal/specification-history.json", ContextDeliveryMode.OnDemandFile),
            ("goal/effective-acceptance-criteria-corrections.json", ContextDeliveryMode.InlineFull),
            (CurrentBrief, ContextDeliveryMode.InlineFull)
        };
        foreach (var (identity, mode) in expectedModes)
        {
            var before = Section(disabled, identity);
            var after = Section(enabled, identity);
            Assert.Equal(mode, before.DeliveryMode);
            Assert.Equal(mode, after.DeliveryMode);
            Assert.Equal(before.ContentHash, after.ContentHash);
            Assert.Equal(before.ByteCount, after.ByteCount);
        }
    }

    private static void AssertSameOutput(WorkerContextPackage expected, WorkerContextPackage actual)
    {
        Assert.Equal(WorkerContextPackageBuilder.Render(expected), WorkerContextPackageBuilder.Render(actual));
        Assert.Equal(JsonSerializer.Serialize(WorkerContextPackageBuilder.CreateReceipt(expected)),
            JsonSerializer.Serialize(WorkerContextPackageBuilder.CreateReceipt(actual)));
    }

    private static WorkerContextSectionReceipt Section(WorkerContextPackageReceipt receipt, string identity) =>
        Assert.Single(receipt.Sections, section => section.LogicalIdentity == identity);

    private static IEnumerable<WorkerContextSectionReceipt> UnmovedSections(WorkerContextPackageReceipt receipt) =>
        receipt.Sections.Where(section => section.LogicalIdentity != Manifest && !MovedIdentities.Contains(section.LogicalIdentity));

    private static string RegistryPath(string identity) => identity["context/".Length..];

    private static string RegistrySentinel(string identity) => $"body-sentinel:{RegistryPath(identity)}";

    private sealed class Fixture : IDisposable
    {
        public Fixture(AgentRole role, bool reviewHistory = false)
        {
            Task = new TaskSpec(TaskId.New(), "Implement the scoped change.", role);
            var review = new TaskSpec(TaskId.New(), "Review the scoped change.", AgentRole.Reviewer);
            Goal = new Goal(GoalId.New(), "Preserve complete context.", [Task, review]);
            if (reviewHistory)
            {
                review.RecordVerification(new TaskVerificationRecord("review", ".", 0, "reviewed", "", RecordedAt,
                    MergedReviewFindings:
                    [new ReviewFinding("finding", ReviewFindingState.Open, new ReviewFindingLocation("src/One.cs", "One.Run"), "Finding")]));
            }

            Root = InfrastructureTestSupport.CreateTempDirectory();
            ContextDirectory = Path.Combine(Root, ".orchestrator-context", Goal.Id.Value);
            Directory.CreateDirectory(ContextDirectory);
            var sections = new (string Identity, int Size)[]
            {
                (Guidance, 24_600), (Survey, 23_000), (PriorTaskEvidence, 20_900),
                (PlannerPlan, 14_300), (PriorGoalEvidence, 100)
            };
            var artifacts = sections.Select(section =>
            {
                var path = RegistryPath(section.Identity);
                var sentinel = RegistrySentinel(section.Identity);
                var bytes = Encoding.UTF8.GetBytes(sentinel + new string('x', section.Size - sentinel.Length));
                File.WriteAllBytes(Path.Combine(ContextDirectory, path), bytes);
                return new { path, exists = true, sha256 = WorkerContextArtifact.Hash(bytes), roleVisibility = new[] { role.ToString() }, hashVerified = true };
            }).ToArray();
            File.WriteAllBytes(Path.Combine(ContextDirectory, "artifact-registry.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { artifacts }));
        }

        public string Root { get; }
        public string ContextDirectory { get; }
        public Goal Goal { get; }
        public TaskSpec Task { get; }

        public TaskBriefSource Brief(string instruction = "Implement.") => TypedBriefSourceFixture.Create(Goal, Task, instruction);

        public WorkerContextPackage Build(TaskBriefSource brief, bool enabled, WorkerProfile? profile = null) =>
            WorkerProfileDispatcher.BuildContextPackage(Goal, Task, Root, ContextDirectory, brief,
                workerProfile: profile, reducedDeveloperPackage: enabled);

        public void AddTimeline(string note) => Goal.Append(new ProgressEvent(Goal.Id, null, ProgressKind.TaskNote, note, RecordedAt));

        public byte[] TimelineBytes() => WorkerProfileDispatcher.SerializeSemanticTimeline(Goal.Timeline, Root, ContextDirectory);

        public void AddProtectedSpecification()
        {
            const string criterion = "Retain the complete content.";
            var answer = "Keep the operator's complete clarification verbatim. " + new string('x', 256);
            Goal.SetRefinedSpec(new RefinedSpec("Contract", [criterion], VerificationClass.TestVerifiable,
                [new RefinedSpecDecision("What content is preserved?", answer, "Preserve the contract.")],
                [new RefinedSpecOpenQuestion("question", "What content is preserved?", "contract", "Answered", answer)])
            {
                ClarificationAnswerHistory = [new HumanInputAnswerRecord("answer", answer, RecordedAt)]
            }, RecordedAt);
            Assert.True(Goal.AddEffectiveAcceptanceCriteriaCorrection(new EffectiveAcceptanceCriteriaCorrection(
                criterion, "Preserve the complete context in the workspace.", "operator", RecordedAt, null, ProgressKind.GoalPolicyDecision)));
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}

using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Text;
using System.Text.Json;

// Parallel-safe: each case owns its workspace and package inputs.
public sealed class DeveloperReducedPackageTests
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
    [Xunit.InlineData(false, ContextDeliveryMode.MandatoryFile)]
    [Xunit.InlineData(true, ContextDeliveryMode.OnDemandFile)]
    public void PrepareTaskForwardsOptInToTheRecordedPackage(bool enabled, ContextDeliveryMode expectedMode)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Implement the scoped change.", AgentRole.Developer);
            var goal = kernel.CreateGoal("Preserve complete context.", [task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            var prepared = WorkerProfileDispatcher.PrepareTask(kernel, goal, task,
                new WorkerProfile("codex-cli", "codex exec --sandbox {sandboxMode} --cd {workingDirectory}"),
                Path.Combine(root, "prompts"), root, RecordedAt,
                providerName: "OpenAI", modelName: AgentCatalog.OpenAiSolSubscriptionModelAlias,
                integrationBranch: "main", reducedDeveloperPackage: enabled);

            var receipt = Assert.IsType<WorkerContextPackageReceipt>(prepared.Task.LastDispatch?.ContextPackageReceipt);
            Assert.Equal(expectedMode, Section(receipt, Timeline).DeliveryMode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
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
        var profile = autoLoad ? WorkerProfileCatalog.Default().Profiles.Single(p => p.Name == "codex-cli") : null;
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

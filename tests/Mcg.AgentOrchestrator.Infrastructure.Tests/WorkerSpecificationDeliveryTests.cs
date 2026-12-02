using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class WorkerSpecificationDeliveryTests
{
    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Developer)]
    [Xunit.InlineData(AgentRole.Planner)]
    [Xunit.InlineData(AgentRole.Reviewer)]
    [Xunit.InlineData(AgentRole.Tester)]
    public void KernelThroughDispatcherDeliversOneCompleteCurrentView(AgentRole role)
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(role, true);
        var source = Artifact(fixture.Package, "goal/refined-spec.json");
        var current = Artifact(fixture.Package, "goal/current-specification.json");
        Assert.Equal(ContextDeliveryMode.OnDemandFile, source.DeliveryMode);
        Assert.Equal(ContextDeliveryMode.InlineFull, current.DeliveryMode);
        var currentView = WorkerSpecificationComparisonTests.Expand(current.AuthoritativeBytes!);
        if (role == AgentRole.Developer)
        {
            var history = Artifact(fixture.Package, "goal/specification-history.json");
            Assert.Equal(ContextDeliveryMode.OnDemandFile, history.DeliveryMode);
            Assert.Equal(history.MandatoryRelativePath, Assert.IsType<string>(currentView["FullSourcePath"]?.GetValue<string>()));
            Assert.True(currentView.Remove("FullSourcePath"));
        }
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(source.AuthoritativeBytes!), currentView));
        var body = fixture.Goal.RefinedSpec!.Decisions.Single().Choice;
        Assert.Equal(1, Encoding.UTF8.GetString(current.AuthoritativeBytes!).Split(System.Text.Json.JsonSerializer.Serialize(body)[1..^1], StringSplitOptions.None).Length - 1);
        Assert.Contains("Unique brief requirement", fixture.Prompt, StringComparison.Ordinal);
        Assert.Contains("Preserve unique operations.", fixture.Prompt, StringComparison.Ordinal);
        Assert.Equal([role], current.RoleVisibility);
        Assert.Equal(1, fixture.Prompt.Split("INLINE FULL: identity=goal/current-specification.json;", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("INLINE FULL: identity=goal/refined-spec.json;", fixture.Prompt, StringComparison.Ordinal);

        const string waiverIdentity = "goal/criterion-waivers.json";
        Assert.DoesNotContain(fixture.Package.Artifacts, artifact => artifact.Identity.Value == waiverIdentity);

        var criterion = fixture.Goal.RefinedSpec!.AcceptanceCriteria[0];
        var recordedAt = DateTimeOffset.UnixEpoch.AddDays(1);
        Assert.True(fixture.Goal.AddEffectiveAcceptanceCriteriaCorrection(
            EffectiveAcceptanceCriteriaCorrection.Waiver(criterion, "Requirement moved.", "maintainer", recordedAt)));
        var brief = fixture.Kernel.BuildTaskBriefSource(fixture.Goal.Id, fixture.Task.Id);
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root, brief);
        var artifact = Artifact(package, waiverIdentity);
        var bytes = Assert.IsType<byte[]>(artifact.AuthoritativeBytes);
        Assert.Equal(WorkerContextArtifact.Hash(bytes), artifact.ContentHash);
        using var projection = JsonDocument.Parse(bytes);
        var waiver = Assert.Single(projection.RootElement.GetProperty("waivers").EnumerateArray());
        Assert.Equal(0, waiver.GetProperty("criterionIndex").GetInt32());
        Assert.Equal("Requirement moved.", waiver.GetProperty("reason").GetString());
        Assert.Equal("maintainer", waiver.GetProperty("actor").GetString());
        Assert.Equal(recordedAt, waiver.GetProperty("recordedAt").GetDateTimeOffset());
    }

    [Xunit.Theory]
    [Xunit.InlineData("missing", "typed-materialization-unavailable")]
    [Xunit.InlineData("corrupt", "typed-identity-hash-mismatch")]
    [Xunit.InlineData("stale", "typed-identity-hash-mismatch")]
    [Xunit.InlineData("directory", "typed-materialization-unavailable")]
    public void RequiredSourceFailureCannotBeHiddenByCurrentView(string failure, string reason)
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, true);
        var artifact = Artifact(fixture.Package, "goal/refined-spec.json");
        var path = Path.Combine(fixture.Root, artifact.MandatoryRelativePath!);
        if (failure is "missing" or "directory") File.Delete(path);
        if (failure == "directory") Directory.CreateDirectory(path);
        if (failure is "corrupt" or "stale") File.WriteAllText(path, failure == "stale" ? "old candidate spec" : "invalid");
        var error = Assert.Throws<WorkerContextPreparationException>(() => WorkerContextRenderer.Render(
            fixture.Source, fixture.Package, fixture.Root, WorkerContextDeliveryPolicy.Initial));
        Assert.Equal(reason, error.Reason);
        Assert.Equal(artifact.Identity, error.Identity);
    }

    [Xunit.Fact]
    public void SupersededVersionsRemainActualRecordsAndCurrentCriteriaStayExact()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, true);
        Assert.Equal(2, fixture.Goal.RefinedSpecVersions.Count);
        var old = fixture.Goal.RefinedSpec!;
        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id, old with { AcceptanceCriteria = ["revised exact criterion"] });
        var source = fixture.Kernel.BuildTaskBriefSource(fixture.Goal.Id, fixture.Task.Id);
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root,
            source);
        var view = WorkerSpecificationComparisonTests.Expand(Artifact(package, "goal/current-specification.json").AuthoritativeBytes!);
        Assert.Equal("revised exact criterion", view["AcceptanceCriteria"]![0]!.GetValue<string>());
        var history = Artifact(package, "goal/specification-history.json");
        Assert.Equal(ContextDeliveryMode.OnDemandFile, history.DeliveryMode);
        var versions = JsonNode.Parse(history.AuthoritativeBytes!)!["RefinedSpecVersions"]!.AsArray();
        Assert.Equal(3, versions.Count);
        Assert.Equal(2, versions[0]!["SupersededByVersion"]!.GetValue<int>());
        Assert.Equal(3, versions[1]!["SupersededByVersion"]!.GetValue<int>());
        Assert.Null(versions[2]!["SupersededByVersion"]);
        Assert.Equal("historical criterion", versions[0]!["Spec"]!["AcceptanceCriteria"]![0]!.GetValue<string>());
        Assert.Equal(old.AcceptanceCriteria[0], versions[1]!["Spec"]!["AcceptanceCriteria"]![0]!.GetValue<string>());
        Assert.Equal("revised exact criterion", versions[2]!["Spec"]!["AcceptanceCriteria"]![0]!.GetValue<string>());
    }

    [Xunit.Fact]
    public void WaiverProjectionPointerSurvivesSupersededAnswerRetraction()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        var originalSpec = fixture.Goal.RefinedSpec!;
        var revisedAt = DateTimeOffset.UnixEpoch.AddDays(1);
        const string supersededText = "history";
        fixture.Goal.ReviseBrief("Revised brief", "Clarified scope", revisedAt);
        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id, originalSpec with
        {
            ClarificationAnswerHistory =
            [
                new("old", supersededText, DateTimeOffset.UnixEpoch, SupersededByAnswerId: "current", BriefVersion: 1),
                new("current", "Current answer", revisedAt, BriefVersion: 2)
            ]
        });
        Assert.True(fixture.Goal.AddEffectiveAcceptanceCriteriaCorrection(
            EffectiveAcceptanceCriteriaCorrection.Waiver(originalSpec.AcceptanceCriteria[0], supersededText, "maintainer", revisedAt)));

        var brief = fixture.Kernel.BuildTaskBriefSource(fixture.Goal.Id, fixture.Task.Id);
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root, brief);
        using var projection = JsonDocument.Parse(Artifact(package, "goal/criterion-waivers.json").AuthoritativeBytes!);
        var root = projection.RootElement;
        var pointer = root.GetProperty("answerHistory").GetString()!.Split('#', 2);
        var history = Artifact(package, pointer[0]);
        var historyBytes = File.ReadAllBytes(Path.Combine(fixture.Root, history.MandatoryRelativePath!));
        Assert.Equal(history.ContentHash, WorkerContextArtifact.Hash(historyBytes));
        using var historyDocument = JsonDocument.Parse(historyBytes);
        var answers = pointer[1].Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Aggregate(historyDocument.RootElement, (element, segment) => element.ValueKind == JsonValueKind.Array
                ? element[int.Parse(segment, CultureInfo.InvariantCulture)]
                : element.GetProperty(segment));

        var stale = Assert.Single(root.GetProperty("clarificationAnswers").EnumerateArray()
            .Where(answer => answer.GetProperty("stale").GetBoolean()));
        var superseded = answers[stale.GetProperty("answerIndex").GetInt32()];
        Assert.Equal(supersededText, superseded.GetProperty("Text").GetString());
        Assert.Equal(1, superseded.GetProperty("BriefVersion").GetInt32());
        Assert.Equal("current", superseded.GetProperty("SupersededByAnswerId").GetString());
        var waiver = Assert.Single(root.GetProperty("waivers").EnumerateArray());
        Assert.Equal(string.Empty, waiver.GetProperty("reason").GetString());
        Assert.Equal("maintainer", waiver.GetProperty("actor").GetString());
    }

    [Xunit.Fact]
    public void CompactConsumerKeepsOriginalInlineSourceAndPackageIdentity()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        Assert.Equal(ContextDeliveryMode.InlineFull, Artifact(fixture.Package, "goal/refined-spec.json").DeliveryMode);
        Assert.DoesNotContain(fixture.Package.Artifacts, artifact => artifact.Identity.Value == "goal/current-specification.json");
        var rendered = WorkerContextRenderer.Render(fixture.Source, fixture.Package, fixture.Root, WorkerContextDeliveryPolicy.Initial);
        Assert.Equal(fixture.Prompt, rendered);
    }

    [Xunit.Theory]
    [Xunit.InlineData(0)]
    [Xunit.InlineData(1)]
    [Xunit.InlineData(2)]
    public void EveryDeliveryPolicyPreservesCurrentSpecification(int policy)
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, true);
        var rendered = WorkerContextRenderer.Render(fixture.Source, fixture.Package, fixture.Root, (WorkerContextDeliveryPolicy)policy);
        Assert.Equal(fixture.Prompt, rendered);
        Assert.Equal(1, rendered.Split("INLINE FULL: identity=goal/current-specification.json;", StringSplitOptions.None).Length - 1);
    }

    [Xunit.Fact]
    public void CompletePlannerPlanStaysVerifiedAndReadableAlongsideCurrentView()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, true);
        var plan = "Complete Planner evidence\n" + new string('p', 20000) + "\nunique-plan-tail";
        var bytes = Encoding.UTF8.GetBytes(plan);
        File.WriteAllBytes(Path.Combine(fixture.Root, "planner-plan.md"), bytes);
        File.WriteAllText(Path.Combine(fixture.Root, "artifact-registry.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            artifacts = new[] { new { Path = "planner-plan.md", Exists = true, Sha256 = WorkerContextArtifact.Hash(bytes),
                RoleVisibility = new[] { "Developer", "Tester", "Reviewer" }, HashVerified = true } }
        }));
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root,
            fixture.Source);
        var artifact = Artifact(package, "context/planner-plan.md");
        Assert.Equal(ContextDeliveryMode.MandatoryFile, artifact.DeliveryMode);
        Assert.Equal(bytes, artifact.AuthoritativeBytes);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(fixture.Root, artifact.MandatoryRelativePath!)));
        var rendered = WorkerContextRenderer.Render(fixture.Source, package, fixture.Root, WorkerContextDeliveryPolicy.Initial);
        Assert.Contains("MANDATORY READ: identity=context/planner-plan.md;", rendered, StringComparison.Ordinal);
        Assert.Contains("INLINE FULL: identity=goal/current-specification.json;", rendered, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void DeveloperCurrentSpecificationOmitsSupersededAnswersAndNamesFullSourcePath()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        const string supersededId = "superseded-fixture-answer";
        const string supersededText = "Use the retired routing choice ✓.";
        var spec = fixture.Goal.RefinedSpec! with
        {
            AcceptanceCriteria = ["Preserve the existing connection order.", "Confirm the staging rollout."],
            OperatorOwnedAcceptanceCriteria = ["Confirm the staging rollout."],
            OpenQuestions = [new("operator-check", "Who confirms the rollout?", "Rollout", "Open")],
            ClarificationAnswerHistory =
            [
                new(supersededId, supersededText, DateTimeOffset.UnixEpoch, SupersededByAnswerId: "current"),
                new("current", "Keep the default routing choice.", DateTimeOffset.UnixEpoch.AddDays(1)),
                new("separate", "Preserve the transaction boundary.", DateTimeOffset.UnixEpoch)
            ]
        };
        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id, spec);
        var brief = fixture.Kernel.BuildTaskBriefSource(fixture.Goal.Id, fixture.Task.Id);
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root, brief);
        var prompt = WorkerContextRenderer.Render(brief, package, fixture.Root, WorkerContextDeliveryPolicy.Initial);

        var current = Artifact(package, "goal/current-specification.json");
        var fullSource = Artifact(package, "goal/specification-history.json");
        Assert.Equal(ContextDeliveryMode.InlineFull, current.DeliveryMode);
        Assert.Equal(ContextDeliveryMode.OnDemandFile, fullSource.DeliveryMode);
        var currentView = WorkerSpecificationComparisonTests.Expand(current.AuthoritativeBytes!);
        var path = Assert.IsType<string>(currentView["FullSourcePath"]?.GetValue<string>());
        Assert.Equal(fullSource.MandatoryRelativePath, path);
        Assert.Contains(path, prompt, StringComparison.Ordinal);
        var fullSourceBytes = File.ReadAllBytes(Path.Combine(fixture.Root, path));
        Assert.Equal(fullSource.ContentHash, WorkerContextArtifact.Hash(fullSourceBytes));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(new { fixture.Goal.BriefVersions, fixture.Goal.RefinedSpecVersions }), fullSourceBytes);
        var storedVersions = JsonNode.Parse(fullSourceBytes)!["RefinedSpecVersions"]!.AsArray();
        var storedSpec = Assert.Single(storedVersions, version => version!["IsAuthoritative"]!.GetValue<bool>())!["Spec"]!;
        var storedAnswers = storedSpec["ClarificationAnswerHistory"]!.AsArray();
        var superseded = Assert.Single(storedAnswers, answer => answer!["Id"]!.GetValue<string>() == supersededId);
        Assert.Equal(supersededText, superseded!["Text"]!.GetValue<string>());
        Assert.Equal("current", superseded["SupersededByAnswerId"]!.GetValue<string>());
        Assert.True(currentView.Remove("FullSourcePath"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(CurrentSpecificationProjection.SourceBytes(spec)), currentView));

        Assert.Equal(spec.AcceptanceCriteria, currentView["AcceptanceCriteria"]!.AsArray()
            .Select(criterion => criterion!.GetValue<string>()));
        Assert.Equal(spec.AuthoritativeClarificationAnswerHistory.Select(answer => answer.Text),
            currentView["ClarificationAnswerHistory"]!.AsArray().Select(answer => answer!["Text"]!.GetValue<string>()));
        Assert.False(ContainsInlineText(prompt, supersededId));
        Assert.False(ContainsInlineText(prompt, supersededText));

    }

    [Xunit.Fact]
    public void DeveloperPackageRendersEachCriterionInExactlyOneInlinedSection()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        var (source, package, _) = BuildCriterionQuotationPackage(fixture);
        var prompt = WorkerContextRenderer.Render(source, package, fixture.Root, WorkerContextDeliveryPolicy.RetryFeedback);
        var criteria = fixture.Goal.RefinedSpec!.AcceptanceCriteria;
        var specification = Artifact(package, "goal/current-specification.json");
        Assert.Equal(ContextDeliveryMode.InlineFull, specification.DeliveryMode);
        var inlined = package.Artifacts.Where(artifact => artifact.DeliveryMode == ContextDeliveryMode.InlineFull).ToArray();
        foreach (var criterion in criteria)
        {
            var section = Assert.Single(inlined, artifact =>
                ContainsInlineText(Encoding.UTF8.GetString(artifact.AuthoritativeBytes!), criterion));
            Assert.Equal(specification.Identity, section.Identity);
            Assert.True(ContainsInlineText(prompt, criterion), criterion);
        }

        var projectedObjective = Encoding.UTF8.GetString(Artifact(package, "goal/current-objective.md").AuthoritativeBytes!);
        Assert.Contains("Revisit this requirement: see current specification, acceptance criterion 1", projectedObjective, StringComparison.Ordinal);
        var taskDescription = Encoding.UTF8.GetString(Artifact(package, "task/description.md").AuthoritativeBytes!);
        Assert.Equal("see current specification, acceptance criterion 1", taskDescription);
        Assert.Contains(taskDescription, prompt, StringComparison.Ordinal);
        foreach (var scopeEntry in ScopeEntries)
        {
            Assert.Contains(scopeEntry, projectedObjective, StringComparison.Ordinal);
            Assert.Contains(scopeEntry, prompt, StringComparison.Ordinal);
        }
        Assert.Contains("Brief reminder: see current specification, acceptance criterion 3", prompt, StringComparison.Ordinal);
        Assert.Equal(new[] { "see current specification, acceptance criterion 2: check failed with the captured trace.", IndependentFeedback },
            JsonSerializer.Deserialize<string[]>(Artifact(package, "task/criterion-retry-feedback.json").AuthoritativeBytes!));
        Assert.Contains("check failed with the captured trace.", prompt, StringComparison.Ordinal);
        Assert.Contains(IndependentFeedback, prompt, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("Apply the captured trace.", false, null, false, false)]
    [Xunit.InlineData("Compare the recorded trace before release.", false, null, false, true)]
    [Xunit.InlineData("The trace contradicts this criterion: {criterion}", false, "goal/current-specification.md", false, false)]
    [Xunit.InlineData("{criterion}", false, "goal/current-specification.md", false, false)]
    [Xunit.InlineData("{criterion}", true, "goal/current-specification.md", true, false)]
    [Xunit.InlineData("Inspect the first trace.\r\nKeep the \"café\" trace ✓.", false, "brief/header-residual.md", false, false)]
    [Xunit.InlineData("The trace contradicts this criterion: {criterion}\nKeep the \"café\" trace ✓.", true, "goal/current-specification.md", false, false)]
    public void DeveloperPackagePreservesOneVerbatimAcceptedRetryNote(
        string feedback, bool candidateBound, string? noteIdentity, bool nestedCriteria, bool quoteNoteInPlan)
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        const string criterion = "Keep the confirmed retry response.";
        const string prefixedCriterion = "First confirm: Keep the confirmed retry response.";
        const string longerCriterion = "Keep the confirmed retry response. Retain the accompanying audit records.";
        const string candidate = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var note = feedback.Replace("{criterion}", criterion, StringComparison.Ordinal);
        string[] criteria = nestedCriteria ? [criterion, prefixedCriterion, longerCriterion] : [criterion];
        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id, fixture.Goal.RefinedSpec! with
        {
            AcceptanceCriteria = criteria
        });
        var plan = $"- {criterion}\n- Inspect the captured trace.";
        if (quoteNoteInPlan)
            plan += $"\n- {note}";
        fixture.Kernel.SetTaskVerificationPlan(fixture.Goal.Id, fixture.Task.Id, plan);
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Task.Id, note, RetryCause.NewSourceFinding,
            authoritativeRetryFeedback: true,
            obligation: candidateBound ? RetryCorrectionObligation.ForSourceSizeRatchet(candidate) : null);

        var source = fixture.Kernel.BuildTaskBriefSource(fixture.Goal.Id, fixture.Task.Id);
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root, source);
        var rendered = WorkerContextRenderer.Render(source, package, fixture.Root, WorkerContextDeliveryPolicy.RetryFeedback);
        var prepared = WorkerCommandTemplate.Prepare(source.ToTaskBrief(rendered), "codex-cli", "codex {promptPath}", fixture.Root);
        var prompt = File.ReadAllText(prepared.PromptPath);
        Assert.Equal(2, prompt.Split(note, StringSplitOptions.None).Length);
        var verificationPlan = Encoding.UTF8.GetString(Artifact(package, "task/verification-plan.md").AuthoritativeBytes!);
        var expectedPlan = "- See current specification, acceptance criterion 1.\n- Inspect the captured trace.";
        if (quoteNoteInPlan)
            expectedPlan += "\n- See the accepted retry note in task/criterion-retry-feedback.json.";
        expectedPlan += $"{Environment.NewLine}{Environment.NewLine}Full verification plan (on demand): {FullPlanPath(fixture.Goal, fixture.Task)}";
        Assert.Equal(expectedPlan, verificationPlan);
        Assert.Contains(verificationPlan, prompt, StringComparison.Ordinal);
        var feedbackArtifact = Artifact(package, "task/criterion-retry-feedback.json");
        Assert.Equal(new[] { noteIdentity is null ? note : $"See accepted retry note, item 1, in {noteIdentity}." },
            JsonSerializer.Deserialize<string[]>(feedbackArtifact.AuthoritativeBytes!));
        if (noteIdentity is not null)
        {
            var noteSection = Artifact(package, noteIdentity);
            var projection = WorkerContextPackageBuilder.RenderArtifact(noteSection);
            Assert.Contains("## Accepted retry note (item 1)" + Environment.NewLine, projection, StringComparison.Ordinal);
            Assert.Contains(note, projection, StringComparison.Ordinal);
            Assert.Contains(projection, prompt, StringComparison.Ordinal);
        }

        var criterionSection = Assert.Single(package.Artifacts, artifact =>
            artifact.DeliveryMode == ContextDeliveryMode.InlineFull &&
            ContainsInlineText(Encoding.UTF8.GetString(artifact.AuthoritativeBytes!), criterion));
        if (noteIdentity == "goal/current-specification.md")
        {
            Assert.Equal(noteIdentity, criterionSection.Identity.Value);
            var payload = Encoding.UTF8.GetString(criterionSection.AuthoritativeBytes!);
            using var specJson = JsonDocument.Parse(payload.Split("~~~", StringSplitOptions.None)[1]["json".Length..]);
            Assert.Equal(criteria, specJson.RootElement.GetProperty("AcceptanceCriteria").EnumerateArray().Select(item => item.GetString()));
            foreach (var criterionText in criteria)
            {
                Assert.Contains(criterionText, payload, StringComparison.Ordinal);
                Assert.Contains(criterionText, prompt, StringComparison.Ordinal);
            }
        }

        var receipt = WorkerRetryFeedbackPromptGuard.Validate(fixture.Goal, fixture.Task, package,
            WorkerContextPackageBuilder.CreateReceipt(package), prepared.PromptPath);
        Assert.Equal(RetryFeedbackDeliveryClassifier.HashFeedback(note), receipt!.RetryFeedbackPromptReceipt!.AcceptedFeedbackSha256);
        Assert.Equal(candidateBound ? candidate : null, receipt.RetryFeedbackPromptReceipt.ObligationCandidateSha);

        if (noteIdentity == "goal/current-specification.md")
        {
            var invalidReference = WorkerContextArtifact.Create(feedbackArtifact.Identity, feedbackArtifact.Kind,
                JsonSerializer.SerializeToUtf8Bytes(new[] { $"See accepted retry note, item 2, in {noteIdentity}." }),
                feedbackArtifact.RoleVisibility, feedbackArtifact.DeliveryMode, feedbackArtifact.ContractVersion);
            var invalidPackage = package with
            {
                Artifacts = package.Artifacts.Select(artifact => artifact == feedbackArtifact ? invalidReference : artifact).ToArray()
            };
            File.WriteAllText(prepared.PromptPath, WorkerContextPackageBuilder.Render(invalidPackage));
            var error = Assert.Throws<WorkerSubscriptionPreflightException>(() =>
                WorkerRetryFeedbackPromptGuard.Validate(fixture.Goal, fixture.Task, invalidPackage,
                    WorkerContextPackageBuilder.CreateReceipt(invalidPackage), prepared.PromptPath));
            Assert.Equal("retry-feedback-not-delivered", error.ErrorCode);
            Assert.Contains("does not resolve", error.Message, StringComparison.Ordinal);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData("Retain the operator-selected recovery trace.", false, null)]
    [Xunit.InlineData("Retain the \"recovery trace\".", false, "brief/header-residual.md")]
    [Xunit.InlineData("Use this recovery check: {criterion}", true, "goal/current-specification.md")]
    public void DeveloperRetryReusesAcceptedNoteForResolvedHumanInput(
        string answer, bool candidateBound, string? noteIdentity)
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        const string question = "Which recovery instruction should the Developer apply?";
        const string candidate = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var spec = fixture.Goal.RefinedSpec!;
        var note = answer.Replace("{criterion}", spec.AcceptanceCriteria.Single(), StringComparison.Ordinal);
        var objective = $"## Scope\n- Replay the recovery check.\n- Operator instruction: {note}";
        fixture.Goal.ReviseBrief(objective, "Record the recovery scope.", DateTimeOffset.UnixEpoch.AddDays(1));
        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id, spec);
        var request = fixture.Kernel.RequestHumanInput(fixture.Goal.Id, fixture.Task.Id, question);
        fixture.Kernel.SubmitHumanInput(request.Id, note);
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Task.Id, note, RetryCause.NewSourceFinding,
            authoritativeRetryFeedback: true,
            obligation: candidateBound ? RetryCorrectionObligation.ForSourceSizeRatchet(candidate) : null);

        var source = fixture.Kernel.BuildTaskBriefSource(fixture.Goal.Id, fixture.Task.Id);
        Assert.Contains(source.Segments.SelectMany(segment => segment.Lines),
            line => line.Contains($"{question} → {note}", StringComparison.Ordinal));
        source = source with
        {
            Segments = [new TaskBriefSegment([$"Prior context: {note}"], RoleVisibility: [source.Role]), .. source.Segments]
        };
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root,
            source, humanInputRequests: [request]);
        var rendered = WorkerContextRenderer.Render(source, package, fixture.Root, WorkerContextDeliveryPolicy.RetryFeedback);
        var prepared = WorkerCommandTemplate.Prepare(source.ToTaskBrief(rendered), "codex-cli", "codex {promptPath}", fixture.Root);
        var receipt = WorkerRetryFeedbackPromptGuard.Validate(fixture.Goal, fixture.Task, package,
            WorkerContextPackageBuilder.CreateReceipt(package), prepared.PromptPath);

        var prompt = File.ReadAllText(prepared.PromptPath);
        Assert.Equal(2, prompt.Split(note, StringSplitOptions.None).Length);
        Assert.Equal(RetryFeedbackDeliveryClassifier.HashFeedback(note), receipt!.RetryFeedbackPromptReceipt!.AcceptedFeedbackSha256);
        Assert.Equal(candidateBound ? candidate : null, receipt.RetryFeedbackPromptReceipt.ObligationCandidateSha);
        var reference = noteIdentity is null
            ? "See the accepted retry note in task/criterion-retry-feedback.json."
            : $"See accepted retry note, item 1, in {noteIdentity}.";
        Assert.Contains($"{question} → {reference}", prompt, StringComparison.Ordinal);
        Assert.Contains($"Prior context: {reference}", prompt, StringComparison.Ordinal);
        Assert.Contains($"- Operator instruction: {reference}", prompt, StringComparison.Ordinal);
        Assert.Contains("- Replay the recovery check.", prompt, StringComparison.Ordinal);
        var originalObjective = Artifact(package, "goal/objective.md");
        Assert.Equal(ContextDeliveryMode.OnDemandFile, originalObjective.DeliveryMode);
        Assert.Equal(objective, File.ReadAllText(Path.Combine(fixture.Root, originalObjective.MandatoryRelativePath!)));
    }

    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Tester)]
    [Xunit.InlineData(AgentRole.Reviewer)]
    public void NonDeveloperPackagesKeepCriterionRenderings(AgentRole role)
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(role, false);
        var (source, package, task) = BuildCriterionQuotationPackage(fixture);
        var prompt = WorkerContextRenderer.Render(source, package, fixture.Root, WorkerContextDeliveryPolicy.RetryFeedback);
        var spec = fixture.Goal.RefinedSpec!;
        Assert.Equal(CurrentSpecificationProjection.SourceBytes(spec), Artifact(package, "goal/refined-spec.json").AuthoritativeBytes);
        Assert.DoesNotContain(package.Artifacts, artifact => artifact.Identity.Value == "goal/current-specification.json");
        Assert.Equal(CurrentSpecificationProjection.ProjectObjective(fixture.Goal.Objective, spec),
            Encoding.UTF8.GetString(Artifact(package, "goal/current-objective.md").AuthoritativeBytes!));
        Assert.Contains($"Brief reminder: {spec.AcceptanceCriteria[2]}", prompt, StringComparison.Ordinal);
        Assert.Equal(task.Description, Encoding.UTF8.GetString(Artifact(package, "task/description.md").AuthoritativeBytes!));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(task.CriterionRetryFeedback),
            Artifact(package, "task/criterion-retry-feedback.json").AuthoritativeBytes);
    }

    [Xunit.Fact]
    public void DeveloperVerificationPlanReferencesOwningSectionsAndNamesFullPlanPath()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        var (_, package, task) = BuildCriterionQuotationPackage(fixture, includePlan: true);
        var plan = Artifact(package, "task/verification-plan.md");
        var objective = Artifact(package, "goal/current-objective.md");
        var objectiveLines = Encoding.UTF8.GetString(objective.AuthoritativeBytes!).ReplaceLineEndings("\n").Split('\n');
        var feedback = Artifact(package, "task/criterion-retry-feedback.json");
        var feedbackItems = JsonSerializer.Deserialize<string[]>(feedback.AuthoritativeBytes!)!;
        var criteria = fixture.Goal.RefinedSpec!.AcceptanceCriteria;

        Assert.Equal(ContextDeliveryMode.InlineFull, plan.DeliveryMode);
        Assert.Equal(ContextDeliveryMode.InlineFull, objective.DeliveryMode);
        Assert.Equal(ContextDeliveryMode.InlineFull, feedback.DeliveryMode);
        var path = FullPlanPath(fixture.Goal, task);
        var expected = string.Join("\r\n",
            "## Verification steps",
            $"- See {objective.Identity.Value}, line 2.",
            $"* See {objective.Identity.Value}, line 8.",
            $"2. See {objective.Identity.Value}, line 9.",
            "- See current specification, acceptance criterion 1.",
            "- See task/criterion-retry-feedback.json, item 1.",
            "- See task/criterion-retry-feedback.json, item 2.",
            "- See task/criterion-retry-feedback.json, item 3.",
            "- See task/criterion-retry-feedback.json, item 4.",
            $"- {ActionableCheck}");
        expected += $"{Environment.NewLine}{Environment.NewLine}Full verification plan (on demand): {path}";
        var text = Encoding.UTF8.GetString(plan.AuthoritativeBytes!);
        Assert.Equal(expected, text);
        Assert.Equal(ObjectiveStatement, objectiveLines[1]);
        Assert.Equal(ScopeEntries, objectiveLines[7..9]);
        Assert.EndsWith(": check failed with the captured trace.", feedbackItems[0], StringComparison.Ordinal);
        Assert.Equal(IndependentFeedback, feedbackItems[1]);
        Assert.Equal(MultilineFeedback, feedbackItems[2]);
        Assert.Equal($"see current specification, acceptance criterion 2\n{RetryContinuation}", feedbackItems[3]);
        var normalizedText = text.ReplaceLineEndings("\n");
        foreach (var repeated in criteria.Concat(ScopeEntries.Select(entry => entry[2..])).Append(ObjectiveStatement).Concat(feedbackItems))
            Assert.False(ContainsInlineText(normalizedText, repeated), repeated);

        var fullPlan = Artifact(package, "task/verification-plan-source.md");
        Assert.Equal(ContextDeliveryMode.OnDemandFile, fullPlan.DeliveryMode);
        Assert.Equal(path, fullPlan.MandatoryRelativePath);
        var sourceBytes = Encoding.UTF8.GetBytes(task.VerificationPlan!);
        Assert.Equal(sourceBytes, File.ReadAllBytes(Path.Combine(fixture.Root, path)));
        Assert.Equal(sourceBytes, fullPlan.AuthoritativeBytes);
        Assert.Equal(WorkerContextArtifact.Hash(sourceBytes), fullPlan.ContentHash);
    }

    [Xunit.Fact]
    public void DeveloperPackageRendersNoFactTwiceAcrossManifestPlanAndInlineSections()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        var (source, package, task) = BuildCriterionQuotationPackage(fixture, includePlan: true);
        var prompt = WorkerContextRenderer.Render(source, package, fixture.Root, WorkerContextDeliveryPolicy.RetryFeedback);
        var manifest = Artifact(package, "context/manifest.v1.json");
        var plan = Artifact(package, "task/verification-plan.md");
        var sections = package.Artifacts.Where(artifact => artifact.DeliveryMode == ContextDeliveryMode.InlineFull)
            .ToDictionary(artifact => artifact, artifact => WorkerContextInlinePayloadFixture.ReadText(prompt, artifact.Identity.Value));
        using var manifestDocument = JsonDocument.Parse(sections[manifest]);
        Assert.Equal(new[] { "CompatibilityAliases", "FullInventoryPath", "RoleVisibility" },
            manifestDocument.RootElement.EnumerateObject().Select(property => property.Name));
        var planFacts = InlineFacts(plan.Identity.Value, sections[plan]).ToArray();
        var normalizedPlan = sections[plan].ReplaceLineEndings("\n");
        Assert.DoesNotContain(RetryContinuation, normalizedPlan, StringComparison.Ordinal);
        foreach (var (artifact, text) in sections)
        {
            if (artifact != manifest)
                Assert.DoesNotContain(artifact.ContentHash, sections[manifest], StringComparison.Ordinal);
            if (artifact == plan)
                continue;

            foreach (var fact in InlineFacts(artifact.Identity.Value, text))
            {
                var normalizedFact = fact.ReplaceLineEndings("\n");
                if (normalizedFact.Contains('\n'))
                    Assert.DoesNotContain(normalizedFact, normalizedPlan, StringComparison.Ordinal);
                else
                    Assert.DoesNotContain(normalizedFact, planFacts);
            }
        }

        var criteria = fixture.Goal.RefinedSpec!.AcceptanceCriteria;
        foreach (var required in criteria.Concat(ScopeEntries).Append(ObjectiveStatement).Append(ActionableCheck))
            Assert.True(ContainsInlineText(prompt, required), required);
        for (var index = 0; index < task.CriterionRetryFeedback.Count; index++)
        {
            var delivered = task.CriterionRetryFeedback[index].Replace(criteria[1],
                "see current specification, acceptance criterion 2", StringComparison.Ordinal);
            Assert.True(ContainsInlineText(prompt, delivered), delivered);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Researcher)]
    [Xunit.InlineData(AgentRole.Planner)]
    [Xunit.InlineData(AgentRole.Tester)]
    [Xunit.InlineData(AgentRole.Reviewer)]
    public void NonDeveloperPackagesRenderVerificationPlanAndManifestUnchanged(AgentRole role)
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(role, false);
        var (source, package, task) = BuildCriterionQuotationPackage(fixture, includePlan: true);
        var prompt = WorkerContextRenderer.Render(source, package, fixture.Root, WorkerContextDeliveryPolicy.RetryFeedback);
        foreach (var (identity, bytes, kind) in new[]
        {
            ("task/verification-plan.md", Encoding.UTF8.GetBytes(task.VerificationPlan!), ContextArtifactKind.OperatorInstructions),
            ("context/manifest.v1.json", WorkerContextPackageTests.LegacyInventoryBytes(package), ContextArtifactKind.ContextManifest)
        })
        {
            var artifact = Artifact(package, identity);
            var expected = WorkerContextArtifact.Create(new LogicalArtifactIdentity(identity), kind, bytes, [role],
                ContextDeliveryMode.InlineFull, ContextContractVersion.V1);
            Assert.Equal(bytes, artifact.AuthoritativeBytes);
            Assert.Equal(WorkerContextPackageBuilder.RenderArtifact(expected), WorkerContextPackageBuilder.RenderArtifact(artifact));
            Assert.Contains(WorkerContextPackageBuilder.RenderArtifact(expected), prompt, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(package.Artifacts, artifact => artifact.Identity.Value == "task/verification-plan-source.md");
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".orchestrator-context", "context-manifest")));
    }

    private static IEnumerable<string> InlineFacts(string identity, string text)
    {
        if (identity.EndsWith(".json", StringComparison.Ordinal))
        {
            using var document = JsonDocument.Parse(text);
            return JsonFacts(document.RootElement).ToArray();
        }
        return text.ReplaceLineEndings("\n").Split('\n')
            .Select(line => System.Text.RegularExpressions.Regex.Replace(line.Trim(), @"^(?:[-*+]|[0-9]+[.)])\s+", ""))
            .Where(line => line.Length > 0 && !line.StartsWith('#') &&
                !System.Text.RegularExpressions.Regex.IsMatch(line,
                    @"^See (?:goal/(?:current-)?objective\.md, line|task/criterion-retry-feedback\.json, item|current specification, acceptance criterion) [0-9]+\.$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant) &&
                !line.StartsWith("Full verification plan (on demand): ", StringComparison.Ordinal));
    }

    private static IEnumerable<string> JsonFacts(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(property => JsonFacts(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(JsonFacts),
        JsonValueKind.String => [value.GetString()!],
        _ => []
    };

    private static string FullPlanPath(Goal goal, TaskSpec task) =>
        $".orchestrator-context/{goal.Id.Value}/authoritative/{task.Id.Value}/typed/task/verification-plan-source.md";

    internal static readonly string[] ScopeEntries = ["- Preserve the staging route.", "- Keep the audit sink within scope."];
    private const string IndependentFeedback = "Confirm the trace collector starts before the test.";
    private const string MultilineFeedback = "## Retry report\n\nCompare the recorded destination with the staging route.";
    private const string RetryContinuation = "Compare the retry failure with the fallback record.";
    internal const string ObjectiveStatement = "Keep the current deployment recoverable after routing changes.";
    private const string ActionableCheck = "Compare the captured report with the staging trace.";

    internal static (TaskBriefSource Source, WorkerContextPackage Package, TaskSpec Task) BuildCriterionQuotationPackage(
        WorkerSpecificationComparisonTests.Fixture fixture, bool includePlan = false,
        Func<string, string>? behavioralContractFromObjective = null, string? acceptedRetryNote = null)
    {
        string[] criteria =
        [
            "Store the complete event history for the current deployment.",
            "Check the retry response when the clock reports \"late\".",
            "Preserve the verified café route in the exported configuration."
        ];
        var objective = string.Join("\r\n", new[] { $"Revisit this requirement: {criteria[0]}", ObjectiveStatement, "## Acceptance criteria" }
            .Concat(criteria.Select((criterion, index) => $"{index + 1}. {criterion}")).Append("## Scope").Concat(ScopeEntries));
        fixture.Goal.ReviseBrief(objective, "Add scoped requirements.", DateTimeOffset.UnixEpoch.AddDays(1));
        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id, fixture.Goal.RefinedSpec! with
        {
            BehavioralContract = behavioralContractFromObjective?.Invoke(objective) ?? fixture.Goal.RefinedSpec!.BehavioralContract,
            AcceptanceCriteria = criteria,
            ClarificationAnswerHistory =
            [
                new("retired", "Use the legacy source directory.", DateTimeOffset.UnixEpoch, SupersededByAnswerId: "active"),
                new("active", "Use the configured source directory.", DateTimeOffset.UnixEpoch.AddDays(1))
            ]
        });
        var task = fixture.Kernel.AddTask(fixture.Goal.Id, fixture.Task.RequiredRole, criteria[0]);
        string[] feedback = [$"{criteria[1]}: check failed with the captured trace.", IndependentFeedback];
        var criterionAndContinuation = $"{criteria[1]}\n{RetryContinuation}";
        if (acceptedRetryNote is null)
        {
            fixture.Kernel.RecordCriterionRetryFeedback(fixture.Goal.Id, task.Id,
                includePlan ? [.. feedback, MultilineFeedback, criterionAndContinuation] : feedback);
        }
        else
        {
            fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, task.Id, acceptedRetryNote, RetryCause.NewSourceFinding,
                authoritativeRetryFeedback: true,
                obligation: RetryCorrectionObligation.ForSourceSizeRatchet(new string('b', 40)));
        }
        if (includePlan)
            fixture.Kernel.SetTaskVerificationPlan(fixture.Goal.Id, task.Id, string.Join("\r\n",
                "## Verification steps", $"- {ObjectiveStatement}", $"* {ScopeEntries[0][2..]}", $"2. {ScopeEntries[1][2..]}",
                $"- {criteria[0]}", $"- {feedback[0]}", $"- {IndependentFeedback}",
                $"- {MultilineFeedback.ReplaceLineEndings("\r\n")}",
                $"- {criterionAndContinuation.ReplaceLineEndings("\r\n")}", $"- {ActionableCheck}"));

        var source = fixture.Kernel.BuildTaskBriefSource(fixture.Goal.Id, task.Id);
        source = source with
        {
            Segments = [.. source.Segments, new TaskBriefSegment([$"Brief reminder: {criteria[2]}"], RoleVisibility: [source.Role])]
        };
        return (source, WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, task, fixture.Root, fixture.Root, source), task);
    }

    private static bool ContainsInlineText(string content, string text) =>
        content.Contains(text, StringComparison.Ordinal) ||
        content.Contains(JsonSerializer.Serialize(text)[1..^1], StringComparison.Ordinal);

    private static WorkerContextArtifact Artifact(WorkerContextPackage package, string identity) =>
        Assert.Single(package.Artifacts, artifact => artifact.Identity.Value == identity);
}

using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its worktree and kernel sources.
public sealed class PlannerClassSelectorRefusalTests
{
    private const string Present = "ConductorDriverTestsAcceptanceCoordination";
    private const string Absent = "ConductorDriverTestsAcceptanceLanding";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedClassSelectors_RejectWholeRoundBeforePublishing(bool legacy)
    {
        using var fixture = new Fixture();
        int listingCalls = 0;
        fixture.Kernel.SetTestClassListingSource((goal, task) =>
        {
            listingCalls++;
            return DotnetTestClassListing.Read(goal, task);
        });
        const string otherAbsent = "AbsentFixtureTests";
        var output = legacy ? Directive([Present, Absent, otherAbsent, Absent]) :
            Directive([Present, Absent], "first") + "\n" + Directive([otherAbsent, Absent], "second");

        fixture.Record(output, legacy);

        Assert.Equal(1, listingCalls);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Planner.Status);
        var verification = fixture.Planner.LastVerification!;
        Assert.Equal("planner-output-contract-rejected", verification.CompletionVerdictRule);
        var diagnostic = verification.OrchestratorFailureReason!;
        Assert.Contains($"match no declared test class: '{Absent}', '{otherAbsent}'.", diagnostic);
        Assert.DoesNotContain(Present, diagnostic);
        Assert.EndsWith("then replan.", diagnostic);
        Assert.Empty(fixture.Goal.GateTestObligations);
        Assert.Empty(fixture.Kernel.ExportSnapshot().HumanInputRequests);
    }

    [Theory]
    [InlineData(Present)]
    [InlineData("AcceptanceCoordination")]
    [InlineData("Coordination")]
    [InlineData("BriefOnlyTests")]
    [InlineData("npm ci")]
    [InlineData("make")]
    [InlineData(Absent + ".Runs")]
    public void AllowedSelector_RecordsOriginalObligation(string selector)
    {
        using var fixture = new Fixture("Create NewBriefOnlyTestsFixture and verify it.");

        fixture.Record(Directive([selector]));

        AssertRecorded(fixture, selector);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("throws")]
    public void UnavailableListing_RecordsOriginalObligation(string listingState)
    {
        using var fixture = new Fixture();
        int listingCalls = 0;
        fixture.Kernel.SetTestClassListingSource((_, _) =>
        {
            listingCalls++;
            return listingState switch
            {
                "missing" => null,
                "empty" => [],
                _ => throw new IOException("Listing unavailable")
            };
        });

        fixture.Record(Directive([Absent]));

        Assert.Equal(1, listingCalls);
        AssertRecorded(fixture, Absent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SiblingRepositorySelector_RecordsOriginalObligation(bool includeHomeSelector)
    {
        using var fixture = new Fixture();
        int listingCalls = 0;
        fixture.Kernel.SetTestClassListingSource((goal, task) =>
        {
            listingCalls++;
            return DotnetTestClassListing.Read(goal, task);
        });
        var output = Directive([Absent], "sibling", repository: "sibling");
        if (includeHomeSelector) output += "\n" + Directive([Present], "home", repository: "default");

        fixture.Record(output);

        Assert.Equal(includeHomeSelector ? 1 : 0, listingCalls);
        var obligations = fixture.Goal.GateTestObligations;
        Assert.Equal(includeHomeSelector ? 2 : 1, obligations.Count);
        var sibling = Assert.Single(obligations, item => item.RepositoryKey == "sibling");
        Assert.Equal([Absent], sibling.Selectors);
        if (includeHomeSelector)
        {
            var home = Assert.Single(obligations, item => item.RepositoryKey == "default");
            Assert.Equal([Present], home.Selectors);
        }
        Assert.Empty(fixture.Kernel.ExportSnapshot().HumanInputRequests);
        Assert.NotEqual(WorkTaskStatus.Failed, fixture.Planner.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sibling")]
    public void BriefExemption_DoesNotOverrideRunnerIdentityRefusal(string? repository)
    {
        using var fixture = new Fixture($"Create {Absent}.");
        fixture.Kernel.SetTestIdentityListingSource((_, _) => [new("fixture::existing", Present)]);

        fixture.Record(Directive([Absent], repository: repository));

        Assert.Equal(WorkTaskStatus.Failed, fixture.Planner.Status);
        Assert.Contains($"match no runner-listed test identity: '{Absent}'.",
            fixture.Planner.LastVerification!.OrchestratorFailureReason!);
        Assert.Empty(fixture.Goal.GateTestObligations);
    }

    [Fact]
    public void ClassSnapshot_IsAcquiredOutsideTheRequestLock()
    {
        using var fixture = new Fixture();
        var requestLock = new object();
        var heldDuringSnapshot = new List<bool>();
        var recorder = new PlannerEvidenceRecorder(fixture.Kernel, requestLock, new SystemClock(),
            (_, _, _, _) => { }, null, null, (_, _) =>
            {
                heldDuringSnapshot.Add(Monitor.IsEntered(requestLock));
                return [Present];
            });
        var batch = AgentOutputDirectives.ParseHumanInputRequest(Directive([Present]), AgentRole.Planner);

        Assert.Null(recorder.Record(fixture.Goal, fixture.Planner, batch, null, out _));
        Assert.False(Assert.Single(heldDuringSnapshot));
        AssertRecorded(fixture, Present);
    }

    [Fact]
    public void Listing_ReturnsDeclaredClassFullNames()
    {
        using var fixture = new Fixture();

        Assert.Equal([$"Fixture.{Present}", "Fixture.Outer+OtherCoordinationTests"],
            DotnetTestClassListing.Read(fixture.Goal, fixture.Planner));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"checks":[{"name":"npm ci","type":"command","command":"npm","arguments":["ci"]}]}""")]
    [InlineData("""{"checks":[{"name":"missing","type":"dotnet-test","project":"missing.csproj"}]}""")]
    public void Listing_UnavailableInventory_ReturnsNull(string? manifest)
    {
        using var fixture = new Fixture();
        if (manifest is null) File.Delete(fixture.ManifestPath);
        else File.WriteAllText(fixture.ManifestPath, manifest);

        Assert.Null(DotnetTestClassListing.Read(fixture.Goal, fixture.Planner));
    }

    [Fact]
    public void Listing_MissingDispatchDirectory_ReturnsNull()
    {
        using var fixture = new Fixture(dispatchDirectoryExists: false);

        Assert.Null(DotnetTestClassListing.Read(fixture.Goal, fixture.Planner));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Foo")]
    [InlineData("_x")]
    [InlineData("Foo1")]
    [InlineData("1Foo")]
    [InlineData("@Foo")]
    [InlineData("Foo.Bar")]
    [InlineData("Foo Bar")]
    [InlineData("Foo-Bar")]
    [InlineData("Check(value: 2)")]
    [InlineData("Ünïcode")]
    [InlineData("\u2160a\u0301\u203f\u200d")]
    public void BareIdentifier_MatchesPreAdmission(string selector) =>
        Assert.Equal(GateObligationSelectorPreAdmissionClassifier.IsClassOnly(selector),
            PlannerTestClassListing.IsBareIdentifier(selector));

    [Theory]
    [InlineData("Mcg.Fixture.GlobalTests", "GlobalTests")]
    [InlineData("Mcg.Fixture.GlobalTests.Method", "GlobalTests.Method")]
    public void QualifiedSelectorForGlobalClass_RewritesToExactFullName(string selector, string correction)
    {
        using var fixture = new Fixture();
        var root = Directory.GetParent(fixture.ManifestPath)!.Parent!.FullName;
        File.WriteAllText(Path.Combine(root, "tests", "GlobalTests.cs"),
            "public class GlobalTests { [Xunit.Fact] public void Method() { } }");
        var listing = DotnetTestClassListing.Read(fixture.Goal, fixture.Planner)!;
        Assert.Contains("GlobalTests", listing);
        Assert.Contains($"Fixture.{Present}", listing);

        fixture.Record(Directive([selector]));

        AssertRewrite(fixture, selector, correction, "GlobalTests");
    }

    [Theory]
    [InlineData("GlobalTests")]
    [InlineData("GlobalTests.Method")]
    [InlineData("Fixture.Tests.Present")]
    [InlineData("Fixture.Tests.Present.Runs")]
    public void ExactQualifiedSelector_RecordsOriginalObligation(string selector)
    {
        using var fixture = new Fixture();
        fixture.Kernel.SetTestClassListingSource((_, _) => ["GlobalTests", "Fixture.Tests.Present"]);

        fixture.Record(Directive([selector]));

        AssertRecorded(fixture, selector);
    }

    [Theory]
    [InlineData("Tests.Present", false)]
    [InlineData("Tests.Present.Runs", false)]
    [InlineData("fixture.Tests.Present", false)]
    [InlineData("Tests.Present", true)]
    [InlineData("Tests.Present.Runs", true)]
    [InlineData("fixture.Tests.Present", true)]
    public void DotBoundarySuffixSelector_RewritesToListedFullName(string selector, bool legacy)
    {
        using var fixture = new Fixture("Create tests.Present later.");
        fixture.Kernel.SetTestClassListingSource((_, _) => ["Fixture.Tests.Present"]);

        fixture.Record(Directive([selector]), legacy);

        var correction = selector.EndsWith(".Runs", StringComparison.Ordinal) ? "Fixture.Tests.Present.Runs" : "Fixture.Tests.Present";
        AssertRewrite(fixture, selector, correction, "Fixture.Tests.Present");
    }

    [Theory]
    [InlineData("Mcg.Fixture.GlobalTests.Method", null, 1)]
    [InlineData("Unknown.Missing.Runs", null, 1)]
    [InlineData("Unknown.globaltests", null, 1)]
    [InlineData("Wrong..GlobalTests", null, 0)]
    [InlineData("Wrong.GlobalTests", "sibling", 0)]
    public void ExemptQualifiedSelector_RecordsOriginalObligation(string selector, string? repository, int expectedCalls)
    {
        using var fixture = new Fixture("Create Mcg.Fixture.GlobalTests.Method.");
        int calls = 0;
        fixture.Kernel.SetTestClassListingSource((_, _) =>
        {
            calls++;
            return ["GlobalTests"];
        });

        fixture.Record(Directive([selector], repository: repository));

        Assert.Equal(expectedCalls, calls);
        AssertRecorded(fixture, selector);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("throws")]
    public void QualifiedSelectorUnavailableListing_RecordsOriginalObligation(string state)
    {
        using var fixture = new Fixture();
        int calls = 0;
        fixture.Kernel.SetTestClassListingSource((_, _) =>
        {
            calls++;
            return state switch
            {
                "missing" => null,
                "empty" => [],
                _ => throw new IOException("Listing unavailable")
            };
        });

        fixture.Record(Directive(["Wrong.GlobalTests.Method"]));

        Assert.Equal(1, calls);
        AssertRecorded(fixture, "Wrong.GlobalTests.Method");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusedQualifiedSelector_RejectsRoundBeforePublishing(bool legacy)
    {
        using var fixture = new Fixture();
        int calls = 0;
        fixture.Kernel.SetTestClassListingSource((_, _) =>
        {
            calls++;
            return ["GlobalTests", "Other.GlobalTests", "Fixture.Method"];
        });

        fixture.Record(Directive(["Fixture.Method", "Wrong.GlobalTests.Method"]), legacy);

        Assert.Equal(1, calls);
        Assert.Equal(WorkTaskStatus.Failed, fixture.Planner.Status);
        var verification = fixture.Planner.LastVerification!;
        Assert.Equal("planner-output-contract-rejected", verification.CompletionVerdictRule);
        Assert.Contains("'Wrong.GlobalTests.Method' (use Fixture.Method or GlobalTests.Method or Other.GlobalTests.Method)",
            verification.OrchestratorFailureReason!);
        Assert.Empty(fixture.Goal.GateTestObligations);
        Assert.Empty(fixture.Kernel.ExportSnapshot().HumanInputRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AmbiguousShortSelector_RefusesNamingBothCandidates(bool legacy)
    {
        using var fixture = new Fixture();
        fixture.Kernel.SetTestClassListingSource((_, _) => ["Beta.Tests.Present", "Alpha.Tests.Present"]);

        fixture.Record(Directive(["Tests.Present"]), legacy);

        Assert.Equal(WorkTaskStatus.Failed, fixture.Planner.Status);
        Assert.Contains("'Tests.Present' (use Alpha.Tests.Present or Beta.Tests.Present)",
            fixture.Planner.LastVerification!.OrchestratorFailureReason!);
        Assert.Empty(fixture.Goal.GateTestObligations);
        Assert.Empty(RewriteNotes(fixture));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("single")]
    [InlineData("batch")]
    public void MixedSingleAndAmbiguousSelectors_RefuseWithoutRewrite(string mode)
    {
        using var fixture = new Fixture();
        fixture.Kernel.SetTestClassListingSource((_, _) => ["Fixture.Tests.Present", "GlobalTests", "Other.GlobalTests"]);
        var output = mode == "batch"
            ? Directive(["Tests.Present"], "first") + "\n" + Directive(["Wrong.GlobalTests"], "second")
            : Directive(["Tests.Present", "Wrong.GlobalTests"]);

        fixture.Record(output, mode == "legacy");

        Assert.Equal(WorkTaskStatus.Failed, fixture.Planner.Status);
        var diagnostic = fixture.Planner.LastVerification!.OrchestratorFailureReason!;
        Assert.Contains("'Tests.Present' (use Fixture.Tests.Present)", diagnostic);
        Assert.Contains("'Wrong.GlobalTests' (use GlobalTests or Other.GlobalTests)", diagnostic);
        Assert.Empty(fixture.Goal.GateTestObligations);
        Assert.Empty(fixture.Kernel.ExportSnapshot().HumanInputRequests);
        Assert.Empty(RewriteNotes(fixture));
    }

    [Fact]
    public void RewrittenSelector_PayloadMatchesTestNamesAndReplayDoesNotConflict()
    {
        using var fixture = new Fixture();
        fixture.Kernel.SetTestClassListingSource((_, _) => ["Fixture.Tests.Present"]);
        var batch = AgentOutputDirectives.ParseHumanInputRequest(Directive(["Tests.Present"]), AgentRole.Planner);
        var version = fixture.Goal.AuthoritativeBrief.Version;

        Assert.Null(fixture.Kernel.RecordPlannerEvidenceBatch(fixture.Goal, fixture.Planner, batch, version, out _));
        var obligation = Assert.Single(fixture.Goal.GateTestObligations);
        Assert.NotNull(obligation.PlannerIdentity);
        Assert.Equal(["Fixture.Tests.Present"], obligation.Selectors);
        Assert.Equal(obligation.Selectors, obligation.PlannerEvidence!.Selectors);
        Assert.Null(fixture.Kernel.RecordPlannerEvidenceBatch(fixture.Goal, fixture.Planner, batch, version, out _));
        AssertRewrite(fixture, "Tests.Present", "Fixture.Tests.Present", "Fixture.Tests.Present");
    }

    [Theory]
    [InlineData("Tests.Present", "Fixture.Tests.Present")]
    [InlineData("Tests.Present.Runs", "Fixture.Tests.Present")]
    [InlineData("fixture.Tests.Present", "Fixture.Tests.Present")]
    [InlineData("Mcg.Fixture.GlobalTests", "GlobalTests")]
    [InlineData("Mcg.Fixture.GlobalTests.Method", "GlobalTests")]
    public void RewriteCorrection_EqualsRefusalNamedCorrection(string selector, string entry)
    {
        var rewrite = PlannerClassSelectorRewrite.Rewrite([selector], "", [entry]);
        var refusal = PlannerQualifiedClassSelectorRefusal.Refusal([selector], "", [entry]);

        Assert.NotNull(rewrite);
        Assert.Contains($"'{selector}' (use {rewrite.Map[selector].Candidate})", refusal!);
        Assert.Equal(entry, rewrite.Map[selector].ListingEntry);
        Assert.Null(PlannerClassSelectorRewrite.Rewrite([selector], "", [entry, $"Other.{entry}"]));
    }

    [Fact]
    public void RewriteDoesNotHideMismatchedPayload()
    {
        using var fixture = new Fixture();
        fixture.Kernel.SetTestClassListingSource((_, _) => ["Fixture.Tests.Present"]);
        var batch = AgentOutputDirectives.ParseHumanInputRequest(Directive(["Tests.Present"]), AgentRole.Planner);
        var original = Assert.Single(batch.Directives);
        var mismatched = original with
        {
            PlannerEvidence = original.PlannerEvidence! with { Selectors = ["Fixture.Tests.Present"] }
        };
        batch = batch with { Directive = mismatched, Directives = [mismatched] };

        var diagnostic = fixture.Kernel.RecordPlannerEvidenceBatch(fixture.Goal, fixture.Planner,
            batch, fixture.Goal.AuthoritativeBrief.Version, out _);

        Assert.Contains("Planner ownership requires", diagnostic!);
        Assert.Empty(fixture.Goal.GateTestObligations);
        Assert.Empty(RewriteNotes(fixture));
    }

    private static IEnumerable<string> RewriteNotes(Fixture fixture) =>
        fixture.Goal.Timeline.Where(item => item.Kind == ProgressKind.TaskNote &&
            item.Message.StartsWith("PLANNER_GATE_SELECTOR_REWRITTEN", StringComparison.Ordinal))
            .Select(item => item.Message);

    private static void AssertRewrite(Fixture fixture, string selector, string correction, string entry)
    {
        AssertRecorded(fixture, correction);
        var note = Assert.Single(RewriteNotes(fixture));
        Assert.Contains($"original='{selector}'", note);
        Assert.Contains($"corrected='{correction}'", note);
        Assert.Contains($"listing_entry='{entry}'", note);
    }

    private static void AssertRecorded(Fixture fixture, string selector)
    {
        Assert.Equal([selector], Assert.Single(fixture.Goal.GateTestObligations).Selectors);
        Assert.Empty(fixture.Kernel.ExportSnapshot().HumanInputRequests);
        Assert.NotEqual(WorkTaskStatus.Failed, fixture.Planner.Status);
    }

    private static string Directive(string[] selectors, string key = "gate", string? repository = null) =>
        "PLANNER_EVIDENCE_REQUEST: " + JsonSerializer.Serialize(new
        {
            criterion_index = 1, evidence_key = key, availability = "post-implementation",
            owner = "acceptance-gate", tests = selectors, needed = "candidate receipt",
            reason = "Acceptance executes the candidate", repository
        });

    private sealed class Fixture : IDisposable
    {
        private string Root { get; } = Path.Combine(Path.GetTempPath(), "mcg-class-selectors-" + Guid.NewGuid().ToString("N"));
        internal string ManifestPath => Path.Combine(Root, "config", "acceptance-manifest.json");
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal TaskSpec Planner { get; } = new(TaskId.New(), "Plan", AgentRole.Planner);
        internal Goal Goal { get; }

        internal Fixture(string brief = "Validate Planner class selectors", bool dispatchDirectoryExists = true)
        {
            Directory.CreateDirectory(Path.Combine(Root, "config"));
            File.WriteAllText(ManifestPath, """
                {"checks":[
                  {"name":"fixture","type":"dotnet-test","project":"tests/Fixture.Tests.csproj"},
                  {"name":"npm ci","type":"command","command":"npm","arguments":["ci"]},
                  {"name":"make","type":"command","command":"make","arguments":[]}
                ]}
                """);
            var projectDirectory = Path.Combine(Root, "tests");
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllText(Path.Combine(projectDirectory, "Fixture.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(projectDirectory, "FixtureTests.cs"), $$"""
                namespace Fixture;
                public class {{Present}} { [Xunit.Fact] public void Runs() { } }
                public class Outer
                {
                    public class OtherCoordinationTests { [Xunit.Fact] public void Runs() { } }
                }
                """);
            Kernel.SetDeclaredGateCheckSource(DeclaredGateCheckSource.For(null));
            Kernel.SetTestClassListingSource(DotnetTestClassListing.Read);
            Goal = Kernel.CreateGoal(brief, [Planner]);
            Kernel.SetGoalRefinedSpec(Goal.Id, new RefinedSpec("Validate selectors",
                ["Acceptance executes candidate checks."], VerificationClass.TestVerifiable, [], []));
            Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
            var dispatchDirectory = dispatchDirectoryExists ? Root : Path.Combine(Root, "missing");
            Kernel.RecordTaskDispatch(Goal.Id, Planner.Id,
                new TaskDispatchRecord("planner", "plan", dispatchDirectory, DateTimeOffset.UtcNow));
        }

        internal void Record(string output, bool legacy = false)
        {
            var parsed = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);
            Assert.False(parsed.IsMalformed, parsed.Diagnostic);
            Assert.NotEmpty(parsed.Directives);
            var directive = legacy ? Assert.Single(parsed.Directives) : null;
            var fullOutput = output + "\nWORKER_RESULT:\nfiles: none\ncommands: inspect\ntests: not-run\ncommit: none\nblockers: none\nmodel_fit: adequate\nskills: none\nconfidence: high\nEND_WORKER_RESULT";
            Kernel.RecordDispatchExecutionResult(Goal.Id, Planner.Id, new TaskVerificationRecord(
                "plan", Root, 0, fullOutput, "", DateTimeOffset.UtcNow, WorkerResultPresent: true,
                HumanInputQuestion: directive?.Question, HumanInputKind: directive?.Kind,
                HumanInputEvidenceOwner: directive?.EvidenceOwner,
                DispatchAttemptAt: Planner.LastDispatch!.DispatchedAt,
                PlannerEvidenceBatch: legacy ? new(null, null) : parsed));
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}

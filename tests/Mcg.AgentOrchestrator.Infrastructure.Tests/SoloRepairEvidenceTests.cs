using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloAttributedFailureRouteFixture;

// Parallel-safe: each fixture owns its Git repository, verifier and artifacts.
public sealed class SoloRepairEvidenceTests
{
    private const string FirstCase = "(value: 1)";

    [Fact]
    public async Task ExecutedInheritedRows_RetainExactSelectionAndProof()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, firstCase: FirstCase);
        fixture.Record(fixture.Summary);

        var partition = Read(fixture);
        Assert.Null(partition.Introduced);
        Assert.Equal(new[] { First + FirstCase, Long }, partition.Findings.Select(row => row.Identity).Order().ToArray());
        Assert.All(partition.Findings, finding =>
        {
            Assert.True(finding.Inherited, finding.Reason);
            Assert.Equal(fixture.Context.MainSha, finding.Baseline);
            Assert.Equal(fixture.Summary.AttemptId, finding.Attempt);
            Assert.Equal(fixture.Summary.SoloFailureReceipt!.Evidence, finding.Proof);
            Assert.Contains(AcceptanceTrxTestIdentityResolver.NormalizeSelector(finding.Identity), finding.Request!);
            Assert.NotEmpty(finding.CandidateArtifacts);
            Assert.NotEmpty(finding.BaselineArtifacts);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("dotnet")]
    public async Task CandidateToolEvidenceUnavailable_RetainsObservedTheoryCase(string? missingTool)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true, firstCase: FirstCase);
        fixture.ReplaceProof(proof =>
        {
            var item = Assert.Single(proof.Checks);
            return proof with
            {
                Checks = [item with { Check = item.Check with
                {
                    LaneToolResolution = missingTool is null ? null : new(missingTool),
                    FailureClassification = missingTool is null ? item.Check.FailureClassification :
                        AcceptanceFailureClassifications.MissingTool
                } }]
            };
        });
        fixture.Record(fixture.Summary);

        var partition = Read(fixture);

        var finding = Assert.Single(partition.Findings);
        Assert.Equal(First + FirstCase, finding.Identity);
        Assert.Equal($"{Project}: FullyQualifiedName~{First}", finding.Request);
        Assert.Equal(fixture.Summary.SoloFailureReceipt!.Evidence, finding.Proof);
        Assert.NotEmpty(finding.CandidateArtifacts);
        Assert.Equal(SoloAcceptanceFailureReceiptReader.LaneEvidenceUnavailable, finding.Reason);
        Assert.False(finding.Inherited);
        Assert.Null(partition.Introduced);
    }

    [Theory]
    [InlineData("stale-tree")]
    [InlineData("stale-main")]
    [InlineData("foreign-attempt")]
    [InlineData("foreign-inner-proof")]
    [InlineData("bad-digest")]
    [InlineData("outside-root")]
    [InlineData("unexecuted")]
    [InlineData("reused-attempt")]
    [InlineData("apparatus")]
    [InlineData("sibling-case")]
    public async Task UntrustedRow_RemainsUnresolved(string defect)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var firstIdentity = defect == "sibling-case" ? First + FirstCase : First;
        await fixture.Produce(baselineFails: true, firstCase: defect == "sibling-case" ? FirstCase : null);
        var summary = fixture.Summary;
        var receipt = summary.SoloFailureReceipt!;
        var context = fixture.Context;
        switch (defect)
        {
            case "stale-tree":
                context = context with { CandidateTreeSha = new string('1', 40) };
                break;
            case "stale-main":
                context = context with { MainSha = new string('2', 40) };
                break;
            case "foreign-attempt":
                summary = summary with { SoloFailureReceipt = receipt with { AttemptId = "foreign-attempt" } };
                break;
            case "foreign-inner-proof":
                fixture.ReplaceProof(proof => proof with { Identity = proof.Identity with { GoalId = "foreign-goal" } });
                summary = fixture.Summary;
                break;
            case "bad-digest":
                File.AppendAllText(receipt.Evidence.Path, " ");
                break;
            case "outside-root":
                var outside = Path.Combine(fixture.Root, "outside.trx");
                WriteTrx(outside, false, First, Long);
                fixture.ReplaceProof(proof => proof with
                {
                    Checks = proof.Checks.Select(check => check with
                    {
                        Artifacts = [new(outside, SoloAcceptanceFailureEvidenceWriter.Digest(File.ReadAllBytes(outside)))]
                    }).ToArray()
                });
                summary = fixture.Summary;
                break;
            case "unexecuted":
            case "reused-attempt":
                fixture.ReplaceProof(proof => proof with
                {
                    Checks = proof.Checks.Select(check => check with
                    {
                        Check = defect == "unexecuted"
                            ? check.Check with { ExecutedTestCount = 0 }
                            : check.Check with { TestResultIsExplicitCrossAttemptReuse = true }
                    }).ToArray()
                });
                summary = fixture.Summary;
                break;
            case "apparatus":
                fixture.ReplaceProof(proof => proof with
                {
                    Baseline = proof.Baseline with { Disposition = FindingEvidenceArmDisposition.ApparatusFailure }
                });
                summary = fixture.Summary;
                break;
            case "sibling-case":
                var sibling = Path.Combine(receipt.ResultsRoot, "sibling.trx");
                WriteTrx(sibling, false, First + "(value: 2)");
                var digest = SoloAcceptanceFailureEvidenceWriter.Digest(File.ReadAllBytes(sibling));
                fixture.ReplaceProof(proof => proof with
                {
                    BaselineChecks = proof.BaselineChecks.Select(check => proof.Bindings.Any(binding =>
                        binding.TestIdentity == firstIdentity && binding.BaselineCheckName == check.Check.Name)
                        ? check with { Artifacts = [new(sibling, digest)] }
                        : check).ToArray()
                });
                summary = fixture.Summary;
                break;
        }
        fixture.Record(summary);

        var partition = Read(fixture, context);
        Assert.Null(partition.Introduced);
        var unresolved = partition.Findings.Where(row => !row.Inherited).ToArray();
        Assert.NotEmpty(unresolved);
        Assert.All(unresolved, row => Assert.False(string.IsNullOrWhiteSpace(row.Reason)));
        if (defect == "sibling-case")
        {
            Assert.Equal(firstIdentity, Assert.Single(unresolved).Identity);
            Assert.Equal(Long, Assert.Single(partition.Findings.Where(row => row.Inherited)).Identity);
        }
        else
        {
            Assert.Equal(partition.Findings.Count, unresolved.Length);
        }
    }

    [Theory]
    [InlineData(AcceptanceFailureClassifications.BuildPhaseTimeout, true)]
    [InlineData(AcceptanceFailureClassifications.FocusedSelectionReceiptUnreadable, true)]
    [InlineData(AcceptanceFailureClassifications.FocusedSelectionApparatusFailure, false)]
    public async Task BaselineApparatusFailure_RequiresEvidenceOfCheckLocalFault(string classification, bool partitions)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(mixed: true);
        fixture.ReplaceProof(proof =>
        {
            var name = Assert.Single(proof.Bindings.Where(binding => binding.TestIdentity == Unknown)).BaselineCheckName;
            var checks = proof.BaselineChecks.Select(item => item.Check.Name == name
                ? item with { Check = item.Check with { FailureClassification = classification } }
                : item).ToArray();
            return proof with
            {
                Baseline = proof.Baseline with
                {
                    Disposition = FindingEvidenceArmDisposition.ApparatusFailure,
                    Checks = checks.Select(item => item.Check).ToArray()
                },
                BaselineChecks = checks
            };
        });
        fixture.Record(fixture.Summary);

        var retained = fixture.Proof();
        var binding = Assert.Single(retained.Bindings.Where(binding => binding.TestIdentity == Unknown));
        var attribution = Assert.Single(AcceptanceFailureAttributionPlanner.ClassifyBaselineFailures(
            [Unknown], [Unknown], new Dictionary<string, string> { [Unknown] = binding.BaselineCheckName }, retained.Baseline));
        Assert.Equal(AcceptanceTestFailureOrigin.Unattributed, attribution.Origin);
        Assert.Equal(SoloHoldReasons.BaselineUnavailable,
            SoloAcceptanceFailureReceiptReader.Read(fixture.Goal, fixture.Context).Reason);
        var partition = Read(fixture);
        if (!partitions)
        {
            Assert.Null(partition.Introduced);
            Assert.Equal(3, partition.Findings.Count);
            Assert.All(partition.Findings, row => Assert.Equal(SoloHoldReasons.BaselineUnavailable, row.Reason));
            return;
        }

        Assert.Equal(First, Assert.Single(partition.Findings.Where(row => row.Inherited)).Identity);
        Assert.Equal(Long, Assert.Single(partition.Introduced!.FailingTests));
        var unresolved = Assert.Single(partition.Findings.Where(row => row.Reason is not null));
        Assert.Equal(Unknown, unresolved.Identity);
        Assert.Equal($"{Project}: FullyQualifiedName~{Unknown}", unresolved.Request);
        Assert.Equal(SoloHoldReasons.BaselineApparatusOrUnknown, unresolved.Reason);
    }

    [Theory]
    [InlineData("tests/Other.Tests/Other.Tests.csproj", false)]
    [InlineData(null, false)]
    [InlineData("tests/Other.Tests/Other.Tests.csproj", true)]
    [InlineData(null, true)]
    public async Task IntroducedRow_RequiresProjectBindingOnInitialReadAndReplay(string? observedProject, bool sourceAbsent)
    {
        using var fixture = new SoloAttributedFailureRouteFixture(firstTestAbsentAtBaseline: sourceAbsent);
        await fixture.Produce();
        fixture.Record(fixture.Summary);
        var original = Assert.Single(Read(fixture).Findings.Where(row => row.Identity == First));
        Assert.Null(original.Reason);
        Assert.NotNull(original.Feedback);
        SoloAcceptanceFailureReceiptReader.VerifyRetainedRepairProof(fixture.Goal.Id.Value, original);

        fixture.ReplaceProof(proof =>
        {
            var name = Assert.Single(proof.Bindings.Where(binding => binding.TestIdentity == First)).BaselineCheckName;
            var baseline = Assert.Single(proof.BaselineChecks.Where(item => item.Check.Name == name));
            Assert.Equal(sourceAbsent, baseline.Check.BaselineSourceAbsence is not null);
            var checks = proof.BaselineChecks.Select(item => item.Check.Name == name
                ? item with { Check = item.Check with { TestProjectPath = observedProject } }
                : item).ToArray();
            return proof with
            {
                Baseline = proof.Baseline with { Checks = checks.Select(item => item.Check).ToArray() },
                BaselineChecks = checks
            };
        });
        fixture.Record(fixture.Summary);

        var strict = SoloAcceptanceFailureReceiptReader.Read(fixture.Goal, fixture.Context);
        Assert.Null(strict.Failure);
        Assert.Equal(SoloHoldReasons.BaselineResultMismatch, strict.Reason);
        var partition = Read(fixture);
        Assert.Equal(Long, Assert.Single(partition.Introduced!.FailingTests));
        var unresolved = Assert.Single(partition.Findings.Where(row => row.Reason is not null));
        Assert.Equal(First, unresolved.Identity);
        Assert.Equal($"{Project}: FullyQualifiedName~{First}", unresolved.Request);
        Assert.Equal(SoloHoldReasons.BaselineResultMismatch, unresolved.Reason);
        var replayError = Assert.Throws<InvalidDataException>(() => SoloAcceptanceFailureReceiptReader.VerifyRetainedRepairProof(
            fixture.Goal.Id.Value, original with { Proof = fixture.Summary.SoloFailureReceipt!.Evidence }));
        Assert.Equal(SoloHoldReasons.BaselineResultMismatch, replayError.Message);
    }

    [Fact]
    public async Task InheritedRowWithoutExecutedProject_RetainsUnresolvedSelection()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true, firstCase: FirstCase);
        fixture.Record(fixture.Summary);
        Assert.True(Assert.Single(Read(fixture).Findings).Inherited);

        fixture.ReplaceProof(proof => proof with
        {
            Baseline = proof.Baseline with
            {
                Checks = [Assert.Single(proof.Baseline.Checks) with { TestProjectPath = null }]
            },
            BaselineChecks = proof.BaselineChecks.Select(check => check with
            {
                Check = check.Check with { TestProjectPath = null }
            }).ToArray()
        });
        fixture.Record(fixture.Summary);

        var finding = Assert.Single(Read(fixture).Findings);
        Assert.False(finding.Inherited);
        Assert.Equal(SoloHoldReasons.BaselineResultMismatch, finding.Reason);
        Assert.Equal(First + FirstCase, finding.Identity);
        Assert.Equal(Project, finding.Project);
        Assert.Equal($"{Project}: FullyQualifiedName~{First}", finding.Request);
    }

    [Fact]
    public async Task MixedCheck_PartitionsInheritedIntroducedAndUnresolvedRows()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(mixed: true);
        fixture.ReplaceProof(proof => proof with
        {
            Bindings = proof.Bindings.Where(binding => binding.TestIdentity != Unknown).ToArray()
        });
        fixture.Record(fixture.Summary);

        var partition = Read(fixture);
        Assert.Single(partition.Findings.Select(row => row.Check).Distinct());
        Assert.Equal(First, Assert.Single(partition.Findings.Where(row => row.Inherited)).Identity);
        Assert.Equal(Long, Assert.Single(partition.Introduced!.FailingTests));
        Assert.DoesNotContain(First, partition.Introduced.ReproductionDetail!);
        var unresolved = Assert.Single(partition.Findings.Where(row => !row.Inherited && row.Feedback is null));
        Assert.Equal(Unknown, unresolved.Identity);
        Assert.NotNull(unresolved.Request);
        Assert.NotEmpty(unresolved.CandidateArtifacts);
    }

    [Fact]
    public async Task PartialIntroducedOrigins_RetainTheUnattributedIdentity()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce();
        fixture.ReplaceProof(proof => proof with
        {
            Checks = proof.Checks.Select(item => item with
            {
                Check = item.Check with
                {
                    FailingTestAttributions = item.Check.FailingTestAttributions!.Where(row => row.TestIdentity == First).ToArray()
                }
            }).ToArray()
        });
        fixture.Record(fixture.Summary);

        var partition = Read(fixture);

        Assert.Equal(First, Assert.Single(partition.Introduced!.FailingTests));
        var unresolved = Assert.Single(partition.Findings.Where(row => row.Reason is not null));
        Assert.Equal(Long, unresolved.Identity);
        Assert.Equal($"{Project}: FullyQualifiedName~{Long}", unresolved.Request);
        Assert.False(unresolved.Inherited);
    }

    [Fact]
    public async Task IntroducedOnlyWithUnreadableTrx_RetainsTheExactRequest()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(singleRow: true);
        var artifact = Assert.Single(Assert.Single(fixture.Proof().Checks).Artifacts);
        File.Delete(artifact.Path);
        fixture.Record(fixture.Summary);

        var partition = Read(fixture);

        Assert.Null(partition.Introduced);
        var unresolved = Assert.Single(partition.Findings);
        Assert.False(unresolved.Inherited);
        Assert.NotNull(unresolved.Reason);
        Assert.Equal(First, unresolved.Identity);
        Assert.Equal($"{Project}: FullyQualifiedName~{First}", unresolved.Request);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ContradictoryCandidateRows_LeaveOnlyTheirIdentityUnresolved(bool duplicateDefinition, bool baselineFails)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: baselineFails);
        var original = Assert.Single(Assert.Single(fixture.Proof().Checks).Artifacts);
        var trx = XDocument.Load(original.Path);
        var results = trx.Root!.Element("Results")!;
        var row = results.Elements().Single(row => (string?)row.Attribute("testName") == First);
        if (duplicateDefinition)
        {
            var definitions = trx.Root!.Element("TestDefinitions")!;
            var contradictory = new XElement(definitions.Elements().Single(definition =>
                (string?)definition.Attribute("id") == (string?)row.Attribute("testId")));
            contradictory.Element("TestMethod")!.SetAttributeValue("name", "Unknown");
            definitions.Add(contradictory);
        }
        else
        {
            var contradictory = new XElement(row);
            contradictory.SetAttributeValue("outcome", "Passed");
            results.Add(contradictory);
        }
        var extraRows = duplicateDefinition ? 0 : 1;
        var artifact = fixture.WriteLiteralTrx("contradictory.trx", trx.ToString());
        fixture.ReplaceProof(proof => proof with
        {
            Checks = proof.Checks.Select(item => item with
            {
                Artifacts = [artifact],
                Check = item.Check with
                {
                    ExecutedTestCount = item.Check.ExecutedTestCount + extraRows,
                    DiscoveredTestCount = item.Check.DiscoveredTestCount + extraRows
                }
            }).ToArray()
        });
        fixture.Record(fixture.Summary);

        var partition = Read(fixture);

        var proven = Assert.Single(partition.Findings.Where(row => row.Reason is null));
        Assert.Equal(baselineFails, proven.Inherited);
        Assert.Equal(Long, proven.Identity);
        Assert.Equal(artifact, Assert.Single(proven.CandidateArtifacts));
        if (baselineFails)
            Assert.Null(partition.Introduced);
        else
            Assert.Equal(Long, Assert.Single(partition.Introduced!.FailingTests));
        var unresolved = Assert.Single(partition.Findings.Where(row => row.Reason is not null));
        Assert.Equal(First, unresolved.Identity);
        Assert.NotNull(unresolved.Request);
        Assert.Null(unresolved.Feedback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntroducedFallback_RequiresUnambiguousBaselineTheoryCoverage(bool ambiguousMethod)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(singleRow: true, firstCase: FirstCase);
        var receipt = fixture.Summary.SoloFailureReceipt!;
        var path = Path.Combine(receipt.ResultsRoot, "baseline-sibling.trx");
        var sibling = First + "(value: 2)";
        WriteTrx(path, false, sibling, First);
        var trx = XDocument.Load(path);
        var definitions = trx.Root!.Element("TestDefinitions")!;
        var rows = trx.Root!.Element("Results")!;
        var methodRow = rows.Elements().Single(row => (string?)row.Attribute("testName") == First);
        var methodDefinition = definitions.Elements().Single(definition =>
            (string?)definition.Attribute("id") == (string?)methodRow.Attribute("testId"));
        if (!ambiguousMethod)
            methodRow.Remove();
        else
        {
            methodRow.SetAttributeValue("outcome", "Passed");
            definitions.Add(new XElement(methodDefinition));
        }
        var artifact = fixture.WriteLiteralTrx("baseline-sibling.trx", trx.ToString());
        fixture.ReplaceProof(proof =>
        {
            var baseline = Assert.Single(proof.BaselineChecks);
            var red = baseline.Check with
            {
                Passed = false, ExitCode = 1, FailingTestIdentities = [sibling],
                ExecutedTestCount = ambiguousMethod ? 2 : 1, DiscoveredTestCount = ambiguousMethod ? 2 : 1
            };
            return proof with
            {
                Baseline = proof.Baseline with { Passed = false, Disposition = FindingEvidenceArmDisposition.Red, Checks = [red] },
                BaselineChecks = [baseline with { Check = red, Artifacts = [artifact] }]
            };
        });
        fixture.Record(fixture.Summary);

        var partition = Read(fixture);
        var finding = Assert.Single(partition.Findings);
        Assert.Equal(First + FirstCase, finding.Identity);
        Assert.Equal($"{Project}: FullyQualifiedName~{First}", finding.Request);
        Assert.False(finding.Inherited);
        if (ambiguousMethod)
        {
            Assert.Null(partition.Introduced);
            Assert.Equal(SoloHoldReasons.BaselineInheritedOrUncovered, finding.Reason);
        }
        else
        {
            Assert.Equal(finding.Identity, Assert.Single(partition.Introduced!.FailingTests));
            Assert.Null(finding.Reason);
        }
    }

    [Theory]
    [InlineData(false, false, false, "inherited")]
    [InlineData(false, true, false, "introduced")]
    [InlineData(true, false, false, "inherited")]
    [InlineData(true, true, false, "passed")]
    [InlineData(false, false, true, "unresolved")]
    public void FocusedAttribution_RequiresBothExactArms(bool candidatePassed, bool baselinePassed,
        bool wrongCandidateCase, string expected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var candidatePath = Path.Combine(fixture.Root, "candidate.trx");
        var baselinePath = Path.Combine(fixture.Root, "baseline.trx");
        var candidateIdentity = wrongCandidateCase ? First + "(value: 2)" : finding.Identity;
        WriteTrx(candidatePath, candidatePassed, candidateIdentity);
        WriteTrx(baselinePath, baselinePassed, finding.Identity);
        var candidate = FocusedResult(finding, finding.Candidate, candidatePath, candidatePassed, true, candidateIdentity);
        var baseline = FocusedResult(finding, finding.Baseline, baselinePath, baselinePassed, true, finding.Identity,
            FindingEvidenceArm.Baseline);

        var result = SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(
            candidate with { Arms = [Assert.Single(candidate.Arms!), Assert.Single(baseline.Arms!)] },
            finding.Candidate, finding.Baseline, finding, fixture.Root);

        Assert.Equal(expected, result.Outcome);
        Assert.NotEmpty(result.Artifacts);
        Assert.NotEmpty(result.CandidateArtifacts!);
        if (expected == "introduced") Assert.Contains("(trx:", result.Feedback!);
        if (expected == "unresolved") Assert.Contains("did not confirm the original exact failure", result.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovedPairCandidateOnlyTheoryRow_RetiresOrAdmitsWithoutOperatorHold(bool goalAddsEnumeratedProject)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        const string addedProject = "tests/CandidateOnly.Tests/CandidateOnly.Tests.csproj";
        const string projectCase = "(project: \"CandidateOnly.Tests\")";
        var row = goalAddsEnumeratedProject ? projectCase : FirstCase;
        await fixture.Produce(baselineFails: true, singleRow: true, firstCase: row);
        fixture.ReplaceProof(proof => proof with { Checks = proof.Checks.Select(check => check with { Artifacts = [] }).ToArray() });
        fixture.Record(fixture.Summary);
        var goal = fixture.Goal;
        Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
        var finding = Assert.Single(Read(fixture).Findings);
        Assert.Equal(First + row, finding.Identity);
        Assert.False(finding.Inherited);
        Assert.NotNull(finding.Request);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(goal.Id.Value, [finding]);

        var changedPath = goalAddsEnumeratedProject ? addedProject : "unrelated.txt";
        var changedFile = Path.Combine(fixture.Repo, changedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(changedFile)!);
        File.WriteAllText(changedFile, goalAddsEnumeratedProject ? "<Project />" : "unrelated change");
        fixture.Git("add", changedPath);
        fixture.Git("commit", "-m", "Move candidate for focused attribution");
        var candidateSha = fixture.Git("rev-parse", "HEAD");
        var main = fixture.Context.MainSha;
        Assert.NotEqual(finding.Candidate, candidateSha);
        Assert.Equal(main, fixture.Git("merge-base", candidateSha, "main"));
        var changedPaths = fixture.Git("diff", "--name-only", main, candidateSha).Split('\n', StringSplitOptions.TrimEntries);
        Assert.Contains(changedPath, changedPaths);
        var scope = new SoloRepairRecheckScope(true, changedPaths,
            ReverseDependencyTestSelection.Resolved(goalAddsEnumeratedProject ? ["SoloTests"] : []),
            new Dictionary<string, IReadOnlyList<string>> { ["Sample.Tests.SoloTests"] = ["tests/Sample.Tests/SoloTests.cs"] })
            { Reason = "resolved" };
        Assert.Equal(goalAddsEnumeratedProject, new SoloRepairFindingRecheckEligibility(scope).IsAffected(finding));
        var verifier = new FocusedRepairVerifier((checkout, request, runBaseline) =>
        {
            Assert.True(runBaseline);
            Assert.Equal(candidateSha, GoalWorktrees.ResolveRequiredRef(checkout, "HEAD"));
            Assert.Equal(goalAddsEnumeratedProject, File.Exists(Path.Combine(checkout, addedProject)));
            var mergeBase = GitCli.Run(checkout, "merge-base", "HEAD", "main");
            Assert.True(mergeBase.Succeeded, mergeBase.Error);
            Assert.Equal(main, mergeBase.Output.Trim());
            var candidate = WritePassingArm(fixture.Root, finding, candidateSha, FindingEvidenceArm.Candidate, finding.Identity);
            var baseline = WritePassingArm(fixture.Root, finding, mergeBase.Output.Trim(), FindingEvidenceArm.Baseline,
                First + (goalAddsEnumeratedProject ? "(project: \"Sample.Tests\")" : "(value: 2)"));
            return new(request, true, true, "focused attribution", candidate.Checks, Arms: [candidate, baseline]);
        });
        var escalations = new List<string>();
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(candidateSha, main), _ => fixture.Context,
            () => throw new InvalidOperationException("Unexpected Developer route."), _ => GoalLifecycleFacts.None,
            (_, _, detail, _) =>
            {
                escalations.Add(detail);
                return LandingEscalationWriteResult.CompletedWithoutExternalSinks;
            }, (_, _) => AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory),
            readRecheckScope: (_, _, _) => scope);
        var (key, allowCandidatePass) = store.ResolveAttributionRequest(goal.Id.Value, finding, candidateSha, main);

        for (var pass = 0; pass < 3; pass++)
        {
            var result = coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());
            if (result?.Outcome is ConductorAdvanceOutcome.Held hold)
                Assert.NotEqual(SoloHoldReasons.RepairEvidenceRequired, hold.Decision?.DiscriminatingEvidence);
            Assert.Null(SoloBaselineRepairTransitions.ReadEscalatedAttribution(store, goal.Id.Value, candidateSha, main));
        }

        Assert.Empty(escalations);
        Assert.Single(verifier.Requests);
        var proofIdentity = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, candidateSha, main, true, allowCandidatePass);
        var receipt = Assert.IsType<SoloRepairCheckReceipt>(store.ReadVerifiedCheck(key, proofIdentity));
        Assert.Equal("passed", receipt.Outcome);
        Assert.Contains("was not reproduced", receipt.Detail, StringComparison.Ordinal);
        var (active, retired) = store.ReadRepairCandidates(goal.Id.Value);
        if (goalAddsEnumeratedProject)
        {
            Assert.Empty(retired);
            Assert.Equal(finding.Key, Assert.Single(active).Key);
            Assert.True(SoloFreshGateAdmission.WasAdmitted(goal, SoloHoldReasons.RepairValidated, candidateSha, main));
            Assert.Equal(GoalStatus.Verified, goal.Status);
        }
        else
        {
            Assert.Empty(active);
            var retirement = Assert.Single(retired);
            Assert.Equal(finding.Key, retirement.Finding.Key);
            Assert.Equal(key, retirement.SupersedingAttempt);
        }
    }

    [Theory]
    [InlineData("passed", true, true, 1, "passed")]
    [InlineData("failed", false, true, 1, "failed")]
    [InlineData("sibling", true, true, 2, "unresolved")]
    [InlineData("unexecuted", true, false, 1, "unresolved")]
    public void Validation_RequiresTheExecutedOriginalRow(string scenario, bool passed, bool executed,
        int observedCase, string expected)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var trx = Path.Combine(fixture.Root, scenario + ".trx");
        WriteTrx(trx, passed, First + $"(value: {observedCase})");
        var finding = SoloRepairReplaySupport.Finding() with { Identity = First + "(value: 1)" };
        var result = FocusedResult(finding, finding.Main, trx, passed, executed, First + $"(value: {observedCase})");

        var validation = SoloAcceptanceFailureReceiptReader.ReadRepairCheck(result,
            FindingEvidenceArm.Candidate, finding.Main, finding, fixture.Root);

        Assert.Equal(expected, validation.Outcome);
        if (executed) Assert.NotEmpty(validation.Artifacts);
        else Assert.Empty(validation.Artifacts);
    }

    [Theory]
    [InlineData("candidate", "other/Sample.Tests/Sample.Tests.csproj")]
    [InlineData("baseline", "other/Sample.Tests/Sample.Tests.csproj")]
    [InlineData("validation", "other/Sample.Tests/Sample.Tests.csproj")]
    [InlineData("validation", null)]
    public void FocusedRepairProof_RequiresTheOriginalProject(string wrongArm, string? observedProject)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var finding = SoloRepairReplaySupport.Finding();
        var trx = Path.Combine(fixture.Root, "same-identity.trx");
        var validating = wrongArm == "validation";
        WriteTrx(trx, validating, finding.Identity);
        var candidate = FocusedResult(finding, validating ? finding.Main : finding.Candidate, trx, validating, true, finding.Identity);
        var baseline = FocusedResult(finding, finding.Main, trx, false, true, finding.Identity, FindingEvidenceArm.Baseline);
        FocusedEvidenceArmRunResult WrongProject(FocusedEvidenceArmRunResult arm) =>
            arm with { Checks = [Assert.Single(arm.Checks) with { TestProjectPath = observedProject }] };
        var candidateArm = Assert.Single(candidate.Arms!);
        var baselineArm = Assert.Single(baseline.Arms!);

        var result = validating
            ? SoloAcceptanceFailureReceiptReader.ReadRepairCheck(candidate with { Arms = [WrongProject(candidateArm)] },
                FindingEvidenceArm.Candidate, finding.Main, finding, fixture.Root)
            : SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(candidate with
            {
                Arms = [wrongArm == "candidate" ? WrongProject(candidateArm) : candidateArm,
                    wrongArm == "baseline" ? WrongProject(baselineArm) : baselineArm]
            }, finding.Candidate, finding.Main, finding, fixture.Root);

        Assert.Equal("unresolved", result.Outcome);
    }

    internal static FocusedEvidenceRunResult FocusedResult(SoloRepairFinding finding, string sha, string trx,
        bool passed, bool executed, string observedIdentity, FindingEvidenceArm arm = FindingEvidenceArm.Candidate)
    {
        var check = new AcceptanceCheckResult(finding.BaselineCheck!, passed, passed ? 0 : 1, null,
            TestResultPaths: [trx], ExecutedTestCount: executed ? 1 : 0,
            FailingTestIdentities: passed ? [] : [observedIdentity], TestProjectPath: finding.Project)
            { LaneToolResolution = new() };
        return new(finding.Request!, true, passed, "focused test receipt", [check], Arms:
            [new(arm, sha, passed ? FindingEvidenceArmDisposition.Green : FindingEvidenceArmDisposition.Red,
                true, passed, "focused test arm", [check])]);
    }

    internal static FocusedEvidenceArmRunResult WritePassingArm(string root, SoloRepairFinding finding, string sha,
        FindingEvidenceArm kind, params string[] identities)
    {
        var trx = Path.Combine(root, $"{kind}.trx");
        WriteTrx(trx, true, identities);
        var arm = Assert.Single(FocusedResult(finding, sha, trx, true, true, identities[0], kind).Arms!);
        return arm with { Checks = [Assert.Single(arm.Checks) with { ExecutedTestCount = identities.Length }] };
    }

    internal sealed class FocusedRepairVerifier(Func<string, string, bool, FocusedEvidenceRunResult> respond) : IGoalAcceptanceVerifier
    {
        internal List<string> Requests { get; } = [];

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            Requests.Add(request);
            return Task.FromResult(respond(worktreePath, request, runBaselineArm));
        }

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) => throw new InvalidOperationException("Unexpected full acceptance run.");
    }

    internal static SoloRepairPartition Read(SoloAttributedFailureRouteFixture fixture,
        SoloAcceptanceConsumptionContext? context = null) =>
        Assert.IsType<SoloRepairPartition>(SoloAcceptanceFailureReceiptReader.ReadRepairPartition(fixture.Goal,
            context ?? fixture.Context));
}

using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;
using static AttributedFailureDeveloperRouteTests;

// Every repository, database, artifact root and runner belongs to this fixture.
internal sealed class SoloAttributedFailureRouteFixture : IDisposable
{
    internal const string First = "Sample.Tests.SoloTests.Fails";
    internal const string Long = "Sample.Tests.SoloTests.Long";
    internal const string Unknown = "Sample.Tests.SoloTests.Unknown";
    internal const string Project = "tests/Sample.Tests/Sample.Tests.csproj";
    internal const string FirstCollisionProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/first/Mcg.AgentOrchestrator.Infrastructure.Collision.Tests.csproj";
    internal const string SecondCollisionProject = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/second/Mcg.AgentOrchestrator.Infrastructure.Collision.Tests.csproj";
    internal const string ManifestCheckName = "solo tests";
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "mcg-solo-route", Guid.NewGuid().ToString("N"));
    internal string Repo => Path.Combine(Root, "repo");
    internal AgentOrchestratorKernel Kernel { get; private set; } = new();
    internal Goal Goal { get; private set; }
    internal AcceptanceVerificationSummary Summary { get; private set; } = null!;
    internal SoloAcceptanceConsumptionContext Context { get; set; } = null!;
    internal List<TaskId> Starts { get; } = [];
    internal int BaselineRuns { get; private set; }
    internal int CandidateRuns { get; private set; }
    internal Action? BeforeStart { get; set; }
    private readonly bool _vstest;

    internal SoloAttributedFailureRouteFixture(bool committed = true, bool collidingProjectLabels = false,
        bool vstest = false, bool firstTestAbsentAtBaseline = false)
    {
        _vstest = vstest;
        var project = collidingProjectLabels ? SecondCollisionProject : Project;
        var shadowInvocation = collidingProjectLabels ? Invocation(FirstCollisionProject) + "," : "";
        var invocations = vstest ? "" : shadowInvocation + Invocation(project);
        var runner = vstest ? "vstest" : "mtp";
        Directory.CreateDirectory(Path.Combine(Repo, "config"));
        WriteProject(project, includeFirst: !firstTestAbsentAtBaseline);
        if (collidingProjectLabels) WriteProject(FirstCollisionProject);
        File.WriteAllText(Path.Combine(Repo, "config/acceptance-manifest.json"), $$"""
            { "version": 1, "engine": {
              "slotCount": 1, "maxConcurrentShards": 1, "enforceStructuralCoverage": false,
              "mtpInvocations": [{{invocations}}] }, "checks": [
              { "name": "{{ManifestCheckName}}", "type": "dotnet-test", "runner": "{{runner}}",
                "project": "{{project}}", "arguments": [] }
            ], "forbiddenChangedPathGlobs": [] }
            """);
        var baselineFiles = Directory.EnumerateFiles(Repo, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(Repo, path).Replace('\\', '/'), File.ReadAllBytes,
                StringComparer.Ordinal);
        var writer = new FixtureRepositoryWriter(Repo);
        var identity = new FixtureRepositoryWriter.Identity("Solo Route Fixture", "solo@example.invalid", DateTimeOffset.Now);
        writer.Initialize("main");
        File.AppendAllText(Path.Combine(writer.CommonDirectory, "config"),
            $"[user]\n\tname = {identity.Name}\n\temail = {identity.Email}\n");
        var main = writer.WriteSnapshot(baselineFiles, [], "Baseline", identity);
        writer.SelectTip("main", main);
        writer.WriteRef("refs/heads/candidate", main);
        writer.WriteHead("candidate");

        File.WriteAllText(Path.Combine(Repo, "README.md"), "candidate");
        var candidateFiles = new List<string> { "README.md" };
        if (firstTestAbsentAtBaseline)
        {
            WriteProject(project);
            candidateFiles.Add(project);
            candidateFiles.Add(project[..(project.LastIndexOf('/') + 1)] + "SoloTests.cs");
        }
        var candidate = writer.CommitFiles(candidateFiles, "Candidate", identity);
        var commit = Encoding.UTF8.GetString(writer.ReadObject(candidate, "commit"));
        if (!commit.StartsWith("tree ", StringComparison.Ordinal)) throw new InvalidDataException("Commit has no tree.");
        var tree = commit.Substring(5, 40);
        Context = new(candidate, main, tree, main);
        Goal = CompletedGoal(Kernel, committed: committed);

        static string Invocation(string path) => $$"""
            {"project":"{{path}}",
             "executablePathTemplate":"bin/{projectName}/{configuration}/{projectName}{executableExtension}",
             "arguments":["{executable}","--results-directory","{resultsDirectory}","--report-trx","--report-trx-filename","{trxFileName}"]}
            """;

        void WriteProject(string path, bool includeFirst = true)
        {
            var projectDirectory = Path.GetDirectoryName(Path.Combine(Repo, path))!;
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllText(Path.Combine(Repo, path), "<Project />");
            var first = includeFirst ? "[Xunit.Fact] public void Fails() { }" : "";
            File.WriteAllText(Path.Combine(projectDirectory, "SoloTests.cs"), $$"""
                namespace Sample.Tests;
                public class SoloTests {
                    {{first}}
                    [Xunit.Fact] public void Long() { }
                    [Xunit.Fact] public void Unknown() { }
                }
                """);
        }
    }

    internal GoalAcceptanceVerifier CreateVerifier(string checkout, bool baselineThrows = false, bool baselineFails = false,
        bool collidingPassedRows = false, bool mixed = false, bool singleRow = false, string? firstCase = null,
        Action? onFailedBuild = null, bool captureFails = false, Exception? baselineException = null,
        string? baselineMissingToolFor = null, string? baselineCrashFor = null)
    {
        string? candidateTrx = null;
        return new(new GoalAcceptanceVerifierTestOverrides
        {
            BuildStorageRootForTests = new(Path.Combine(Root, "dotnet")),
            ShardPermitRootForTests = Path.Combine(Root, "permits"),
            PartitionVerdictWithinAttemptRerunEnabled = false,
            MainBaselineDiscoveryCacheEnabled = false
        }, (args, directory, _) =>
        {
            var results = Array.IndexOf(args, "--results-directory");
            if (onFailedBuild is not null && args.Contains("build"))
            {
                onFailedBuild();
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(1,
                    "SoloTests.cs(1,1): error CS1002: ; expected\nBuild FAILED."));
            }
            if (results < 0) return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "Build succeeded."));
            Assert.Equal(_vstest, GoalAcceptanceVerifier.IsDotnetTestCommand(args));
            var filename = Array.IndexOf(args, _vstest ? "--logger" : "--report-trx-filename");
            Assert.True(filename >= 0, "The selected runner must request a TRX receipt.");
            var trxFile = args[filename + 1];
            if (_vstest)
            {
                const string trxLogger = "trx;LogFileName=";
                Assert.StartsWith(trxLogger, trxFile);
                trxFile = trxFile[trxLogger.Length..];
            }
            var baseline = !Path.GetFullPath(directory).Equals(Path.GetFullPath(checkout), StringComparison.OrdinalIgnoreCase);
            if (baseline) BaselineRuns++; else CandidateRuns++;
            if (baseline && (baselineThrows || baselineException is not null))
                throw baselineException ?? new InvalidOperationException("Fixture baseline runner failed.");
            var method = Array.IndexOf(args, _vstest ? "--filter" : "--filter-method");
            var selection = method < 0 ? null : args[method + 1];
            if (_vstest && selection is not null)
            {
                const string vstestFilter = "FullyQualifiedName~";
                Assert.StartsWith(vstestFilter, selection);
                selection = selection[vstestFilter.Length..];
            }
            string[] names = selection is null
                ? collidingPassedRows || singleRow ? [First] : mixed ? [First, Long, Unknown] : [First, Long]
                : [selection.Trim('*')];
            if (baseline && baselineMissingToolFor is not null && names.SequenceEqual([baselineMissingToolFor]))
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(9009,
                    "'dotnet' is not recognized as an internal or external command") { LaneToolResolution = new() });
            if (baseline && baselineCrashFor is not null && names.SequenceEqual([baselineCrashFor]))
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(1,
                    "Test host exited before writing results.") { LaneToolResolution = new() });
            if (firstCase is not null)
                names = names.Select(name => name == First ? name + firstCase : name).ToArray();
            var resultsDirectory = args[results + 1];
            Directory.CreateDirectory(resultsDirectory);
            var passed = baseline && (mixed ? names.SequenceEqual([Long]) : !baselineFails);
            var path = Path.Combine(resultsDirectory, trxFile);
            if (collidingPassedRows && !baseline && method < 0) File.WriteAllText(path, CollisionTrx);
            else WriteTrx(path, passed, names);
            if (captureFails)
            {
                // MTP promotes the invocation TRX to its parent directory before attribution.
                if (!baseline)
                    candidateTrx = _vstest ? path : Path.Combine(Path.GetDirectoryName(resultsDirectory)!, trxFile);
                else File.Delete(Assert.IsType<string>(candidateTrx));
            }
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(passed ? 0 : 1,
                collidingPassedRows && !baseline && method < 0 ? "Failed! - Failed: 1, Passed: 3, Skipped: 2, Total: 6." :
                passed ? $"Passed! - Failed: 0, Passed: {names.Length}, Total: {names.Length}." :
                    $"Failed! - Failed: {names.Length}, Passed: 0, Total: {names.Length}.")
            {
                LaneToolResolution = new()
            });
        });
    }

    internal async Task Produce(bool baselineThrows = false, bool buildFails = false, bool baselineFails = false,
        bool collidingPassedRows = false, string? attemptId = null, bool mixed = false,
        string? candidateWorktree = null, Goal? goal = null, bool singleRow = false, string? firstCase = null,
        Exception? baselineException = null, string? baselineMissingToolFor = null, string? baselineCrashFor = null)
    {
        var checkout = candidateWorktree ?? Repo;
        var checkedGoal = goal ?? Goal;
        var failedBuilds = 0;
        var verifier = CreateVerifier(checkout, baselineThrows, baselineFails, collidingPassedRows, mixed,
            singleRow, firstCase, buildFails ? () => failedBuilds++ : null, baselineException: baselineException,
            baselineMissingToolFor: baselineMissingToolFor, baselineCrashFor: baselineCrashFor);
        var baselineDidNotExecute = baselineThrows || baselineException is not null;
        await using var owner = AcceptanceExecutionOwners.CreateAttempt(checkout, checkedGoal.Id,
            options: new(RunId: attemptId ?? "solo-attempt", ResultsPrefix: attemptId is null
                ? Path.Combine(Root, "results") : Path.Combine(Root, attemptId, "results"), IntegrationBranch: "main"));
        var verification = await verifier.RunOwnedAsync(checkout, checkedGoal.Id, ["README.md"], null, null, owner);
        Assert.False(verification.Passed);
        if (buildFails)
        {
            Assert.True(failedBuilds > 0, "The real verifier must execute the failing build command.");
            Assert.Equal(0, BaselineRuns);
            Assert.Equal(0, CandidateRuns);
            Assert.Null(verification.SoloFailureReceipt);
        }
        else
        {
            if (baselineDidNotExecute) Assert.Null(verification.SoloFailureReceipt);
            else
            {
                Assert.NotNull(verification.SoloFailureReceipt);
                Assert.Null(verification.SoloFailureReceipt.CaptureError);
            }
            Assert.True(BaselineRuns > 0, "The real baseline attribution execution must have run.");
            Assert.True(CandidateRuns > 0);
        }
        var failed = verification.Checks!.Where(check => !check.Passed && !check.Advisory).ToArray();
        if (!mixed)
            Assert.All(failed.SelectMany(check => check.FailingTestAttributions ?? []),
                attr => Assert.Equal(baselineDidNotExecute ? AcceptanceTestFailureOrigin.Unattributed :
                    baselineFails ? AcceptanceTestFailureOrigin.Inherited : AcceptanceTestFailureOrigin.Introduced,
                    attr.Origin));
        Summary = AcceptanceVerificationSummary.FromVerification(verification, failed, failed.Select(check => check.Name).ToArray(),
            verification.SoloFailureReceipt?.CandidateSha ?? Context.CandidateSha,
            verification.SoloFailureReceipt?.MainSha ?? Context.MainSha, verification.TestResultPaths,
            buildFails ? null : failed.Where(check => check.FailureClassification != AcceptanceFailureClassifications.MissingTool)
                .Select(check => new AcceptanceCheckAttribution(check.Name,
                baselineDidNotExecute ? AcceptanceFailureOrigin.Unattributed :
                    baselineFails ? AcceptanceFailureOrigin.Inherited : AcceptanceFailureOrigin.Introduced,
                baselineDidNotExecute ? "fixture baseline execution failed" :
                    baselineFails ? "fixture authoritative baseline fails the same identities" :
                    "fixture authoritative baseline is green")).ToArray(), null);
    }

    internal ConductorDriver Driver()
    {
        var driver = MakeDriver(
            getFacts: _ => new(true, false, false, false, false, false),
            getPreReviewEvidenceContext: _ => NoPreReviewContext(Context.CandidateSha),
            recordCriterionRetryFeedback: Kernel.RecordCriterionRetryFeedback,
            retryTaskWithCause: (goal, task, message, round, cause) => Kernel.RetryTaskAutomatically(goal, task, message, cause, retryRoundKind: round),
            dispatchAndStart: goal =>
            {
                BeforeStart?.Invoke();
                var task = goal.Tasks.Single();
                Starts.Add(task.Id);
                DispatchTask(Kernel, goal, task);
                var dispatch = task.LastDispatch!;
                Kernel.RecordTaskProcessStarted(goal.Id, task.Id, new(12345, dispatch.Command, dispatch.WorkingDirectory,
                    "stdout", "stderr", "exit", DateTimeOffset.UtcNow, null, null));
                return DispatchStartOutcome.Started();
            });
        driver.SoloAcceptanceContextReader = _ => Context;
        driver.CohortAttributionRevisionReader = _ => new(Context.CandidateSha, Context.MainSha);
        return driver;
    }

    internal ConductorAdvanceResult Complete(AcceptanceVerificationSummary? summary = null)
    {
        var driver = Driver();
        driver.BeginTick(Kernel, 1);
        var candidate = ConductorParallelAcceptanceCandidate.Create(Goal, 0, [], Context.CandidateSha, Context.MainSha);
        var result = driver.CompleteParallelLandingAcceptance(candidate, ConductorAutonomyPolicy.Permissive, summary ?? Summary, out _);
        Assert.Equal(GoalStatus.AcceptanceFailed, Goal.Status);
        Assert.Empty(Starts);
        Assert.Equal(0, Goal.AutomaticAcceptanceRetryCount);
        return result;
    }

    internal async Task Restart()
    {
        var databasePath = Path.Combine(Root, "state.db");
        _ = StateDbMigrations.EnsureUpToDate(databasePath);
        var repository = new SqliteOrchestratorStateRepository(databasePath);
        await repository.SaveAsync(Kernel);
        Kernel = await repository.LoadAsync();
        Goal = Kernel.GetGoal(Goal.Id);
    }

    internal async Task RefreshMetadata()
    {
        var repository = new SqliteOrchestratorStateRepository(Path.Combine(Root, "state.db"));
        var prior = Goal;
        var persisted = await repository.LoadAsync();
        Assert.Equal(1, Kernel.RefreshTrackedGoals(persisted.ExportSnapshot()));
        Goal = Kernel.GetGoal(Goal.Id);
        Assert.NotSame(prior, Goal);
    }

    internal void Record(AcceptanceVerificationSummary summary)
    {
        Kernel.RecordAcceptanceFailure(Goal.Id, summary.FailedChecks!, summary.BranchHeadSha, summary.MainHeadSha,
            summary.CheckAttributions, summary.BaselineAttestation, summary.AttemptId, summary.SoloFailureReceipt);
        if (Goal.Status == GoalStatus.Verified) Kernel.RouteRecordedAcceptanceFailure(Goal.Id, "Fixture solo failure.");
    }

    internal SoloAcceptanceFailureEvidence Proof() => JsonSerializer.Deserialize<SoloAcceptanceFailureEvidence>(
        File.ReadAllBytes(Summary.SoloFailureReceipt!.Evidence.Path))!;

    internal void ReplaceProof(Func<SoloAcceptanceFailureEvidence, SoloAcceptanceFailureEvidence> replace)
    {
        var receipt = Summary.SoloFailureReceipt!;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(replace(Proof()));
        File.WriteAllBytes(receipt.Evidence.Path, bytes);
        Summary = Summary with { SoloFailureReceipt = receipt with
            { Evidence = receipt.Evidence with { Sha256 = SoloAcceptanceFailureEvidenceWriter.Digest(bytes) } } };
    }

    internal SoloAcceptanceArtifact WriteLiteralTrx(string filename, string xml)
    {
        var path = Path.Combine(Summary.SoloFailureReceipt!.ResultsRoot, filename);
        File.WriteAllText(path, xml);
        return new(path, SoloAcceptanceFailureEvidenceWriter.Digest(File.ReadAllBytes(path)));
    }

    internal SoloAcceptanceArtifact UseCollisionEvidence()
    {
        var artifact = WriteLiteralTrx("collision.trx", CollisionTrx);
        ReplaceProof(proof => proof with
        {
            Checks = proof.Checks.Select(item => item with
            {
                Artifacts = [artifact], CandidateReruns = new Dictionary<string, SoloAcceptanceArtifact>(),
                Check = item.Check with
                {
                    ExecutedTestCount = 4, DiscoveredTestCount = 6, FailingTestIdentities = [First],
                    FailingTestAttributions = item.Check.FailingTestAttributions!.Where(attr => attr.TestIdentity == First)
                        .Select(attr => attr with { CandidateRerun = null }).ToArray()
                }
            }).ToArray(),
            Bindings = proof.Bindings.Where(binding => binding.TestIdentity == First).ToArray()
        });
        return artifact;
    }

    internal const string CollisionTrx = """
        <TestRun id="collision-run">
          <TestDefinitions>
            <UnitTest id="p1"><TestMethod className="Sample.Tests.SoloTests" name="Theory" /></UnitTest>
            <UnitTest id="p2"><TestMethod className="Sample.Tests.SoloTests" name="Theory" /></UnitTest>
            <UnitTest id="p3"><TestMethod className="Sample.Tests.SoloTests" name="Theory" /></UnitTest>
            <UnitTest id="s1"><TestMethod className="Sample.Tests.SoloTests" name="SkippedOne" /></UnitTest>
            <UnitTest id="s2"><TestMethod className="Sample.Tests.SoloTests" name="SkippedTwo" /></UnitTest>
            <UnitTest id="f"><TestMethod className="Sample.Tests.SoloTests" name="Fails" /></UnitTest>
          </TestDefinitions>
          <Results>
            <UnitTestResult testId="p1" testName="Theory(value: &quot;truncated&quot;···)" outcome="Passed" />
            <UnitTestResult testId="p2" testName="Theory(value: &quot;truncated&quot;···)" outcome="Passed" />
            <UnitTestResult testId="p3" testName="Theory(value: &quot;truncated&quot;···)" outcome="Passed" />
            <UnitTestResult testId="s1" testName="SkippedOne" outcome="NotExecuted" />
            <UnitTestResult testId="s2" testName="SkippedTwo" outcome="NotExecuted" />
            <UnitTestResult testId="f" testName="Fails" outcome="Failed">
              <Output><ErrorInfo><Message>exact first line&#13;&#10;second line must stay out</Message></ErrorInfo></Output>
            </UnitTestResult>
          </Results>
          <ResultSummary outcome="Failed"><Counters total="6" executed="4" passed="3" failed="1" notExecuted="2" /></ResultSummary>
        </TestRun>
        """;

    internal string Git(params string[] args)
    {
        var result = InfrastructureTestSupport.RunFixtureGit(Repo, args);
        Assert.True(result.Succeeded, result.Error);
        return result.Output.Trim();
    }

    internal static void WriteTrx(string path, bool passed, params string[] names)
    {
        new XDocument(new XElement("TestRun", new XAttribute("id", Guid.NewGuid()),
            new XElement("TestDefinitions", names.Select((name, i) =>
            {
                var method = AcceptanceTrxTestIdentityResolver.NormalizeSelector(name);
                var separator = method.LastIndexOf('.');
                return new XElement("UnitTest", new XAttribute("id", i),
                    new XElement("TestMethod", new XAttribute("className", method[..separator]),
                        new XAttribute("name", method[(separator + 1)..])));
            })),
            new XElement("Results", names.Select((name, i) => new XElement("UnitTestResult", new XAttribute("testId", i),
                new XAttribute("testName", name), new XAttribute("outcome", passed ? "Passed" : "Failed"),
                passed ? null : new XElement("Output", new XElement("ErrorInfo", new XElement("Message",
                    name == First ? "exact first line\r\nsecond line must stay out" : new string('x', 2100) + "\nsecond line")))))),
            new XElement("ResultSummary", new XAttribute("outcome", passed ? "Completed" : "Failed"),
                new XElement("Counters", new XAttribute("total", names.Length), new XAttribute("executed", names.Length),
                    new XAttribute("passed", passed ? names.Length : 0), new XAttribute("failed", passed ? 0 : names.Length),
                    new XAttribute("notExecuted", 0))))).Save(path);
    }

    public void Dispose()
    {
        var ownedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mcg-solo-route")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(Root).StartsWith(ownedParent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Fixture cleanup escaped its owned root.");
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Root, recursive: true);
    }
}

using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class WorkerContextPackageTests(Xunit.ITestOutputHelper output)
{
    private const string InfrastructureTestProjectName = "Mcg.AgentOrchestrator.Infrastructure.Tests";
    private const string RealProcessShardProbeProjectName = "Mcg.AgentOrchestrator.RealProcessShardProbe";

    [Xunit.Fact]
    public void Planner_contract_retry_without_authoritative_rejected_output_fails_preparation()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteEmptyRegistry(root);
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Correct evidence directive formatting", AgentRole.Planner);
            var goal = kernel.CreateGoal("Preserve rejected research", [task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            kernel.RecordTaskVerification(goal.Id, task.Id,
                new TaskVerificationRecord("worker", root, 1, "bounded preview", "contract rejection",
                    DateTimeOffset.UtcNow.AddMinutes(-1), CompletionVerdictRule: "planner-output-contract-rejected",
                    FullStandardOutputUnavailableReason: "capture-lost", StandardOutputIsAuthoritative: false));
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            kernel.RetryTaskWithAuthoritativeFeedback(goal.Id, task.Id, "Format repair", RetryCause.ContractClarification);

            var error = Assert.Throws<WorkerContextPreparationException>(() => WorkerProfileDispatcher.BuildContextPackage(
                goal, task, root, root, BriefFor(goal, task, "Repair the rejected plan")));

            Assert.Equal("capture-lost", error.Reason);
            Assert.Equal("task/rejected-planner/stdout", error.Identity.Value);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Xunit.Theory]
    [Xunit.InlineData("different-cause")]
    [Xunit.InlineData("later-success")]
    [Xunit.InlineData("later-unrelated-failure")]
    [Xunit.InlineData("different-role")]
    public void Context_does_not_deliver_an_older_or_unrelated_rejected_plan(string scenario)
    {
        var root = CreateTempDirectory();
        try
        {
            WriteEmptyRegistry(root);
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Repair current input",
                scenario == "different-role" ? AgentRole.Developer : AgentRole.Planner);
            var goal = kernel.CreateGoal("Scope recovery evidence", [task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            kernel.RecordTaskVerification(goal.Id, task.Id,
                new TaskVerificationRecord("worker", root, 1, "old rejected plan", "contract rejection",
                    DateTimeOffset.UtcNow.AddMinutes(-2), CompletionVerdictRule: "planner-output-contract-rejected"));
            if (scenario is "later-success" or "later-unrelated-failure")
                kernel.RecordTaskVerification(goal.Id, task.Id,
                    new TaskVerificationRecord("worker", root, scenario == "later-success" ? 0 : 1,
                        "latest output", "", DateTimeOffset.UtcNow.AddMinutes(-1), CompletionVerdictRule: "another-rule"));
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            kernel.RetryTaskWithAuthoritativeFeedback(goal.Id, task.Id, "Repair latest input",
                scenario == "different-cause" ? RetryCause.NewTestFinding : RetryCause.ContractClarification);

            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal, task, root, root, BriefFor(goal, task, "Repair current input"));

            Assert.DoesNotContain(package.Artifacts, artifact => artifact.Identity.Value == "task/rejected-planner/stdout");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static readonly AgentRole[] AllRoles =
    [
        AgentRole.Researcher,
        AgentRole.Planner,
        AgentRole.Developer,
        AgentRole.Tester,
        AgentRole.Reviewer
    ];

    [Xunit.Fact(DisplayName = "Retry_feedback_prompt_guard_records_exact_current_note_delivery_provenance")]
    public void RetryFeedbackPromptGuardRecordsExactCurrentNoteDeliveryProvenance()
    {
        var root = CreateTempDirectory();
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Deliver current retry feedback", [task]);
        const string current = "The stale ratchet is obsolete; apply the current findings.\r\nPreserve the verified behavior.";
        kernel.RetryTaskWithAuthoritativeFeedback(goal.Id, task.Id, current, RetryCause.NewSourceFinding);
        File.WriteAllText(Path.Combine(root, "artifact-registry.json"), "{\"artifacts\":[]}");
        var source = kernel.BuildTaskBriefSource(goal.Id, task.Id);
        var package = WorkerProfileDispatcher.BuildContextPackage(goal, task, root, root, source);
        var artifact = Assert.Single(package.Artifacts, item => item.Identity.Value == "task/criterion-retry-feedback.json");
        var promptPath = Path.Combine(root, "prompt.md");
        File.WriteAllText(promptPath, WorkerContextPackageBuilder.Render(package));

        var receipt = WorkerRetryFeedbackPromptGuard.Validate(
            goal,
            task,
            package,
            WorkerContextPackageBuilder.CreateReceipt(package),
            promptPath);

        var delivery = Assert.IsType<WorkerRetryFeedbackPromptReceipt>(receipt!.RetryFeedbackPromptReceipt);
        Assert.Equal(artifact.ContentHash, delivery.TypedArtifactSha256);
        Assert.Equal(ContextDeliveryMode.InlineFull, delivery.DeliveryMode);
        Assert.Equal(task.Id.Value, delivery.AcceptedRetryTaskId);
        Assert.Contains(current, File.ReadAllText(promptPath), StringComparison.Ordinal);
        Assert.Equal(WorkerContextArtifact.Hash(File.ReadAllBytes(promptPath)), delivery.GeneratedPromptSha256);
    }

    [Xunit.Fact(DisplayName = "Retry_feedback_prompt_guard_fails_closed_for_unrelated_feedback_while_accepted_note_is_current")]
    public void RetryFeedbackPromptGuardFailsClosedForUnrelatedFeedbackWhileAcceptedNoteIsCurrent()
    {
        var root = CreateTempDirectory();
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Reject missing retry feedback", [task]);
        kernel.RetryTaskWithAuthoritativeFeedback(goal.Id, task.Id, "Current accepted correction.", RetryCause.NewSourceFinding);
        var artifact = WorkerContextArtifact.Create(
            new LogicalArtifactIdentity("task/criterion-retry-feedback.json"),
            ContextArtifactKind.AcceptanceCriteria,
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { "Unrelated stale feedback." }),
            [AgentRole.Developer],
            ContextDeliveryMode.InlineFull,
            ContextContractVersion.V1);
        var package = new WorkerContextPackage("ctxpkg-test", ContextContractVersion.V1, AgentRole.Developer, [artifact]);
        var promptPath = Path.Combine(root, "prompt.md");
        File.WriteAllText(promptPath, WorkerContextPackageBuilder.Render(package));

        var error = Assert.Throws<WorkerSubscriptionPreflightException>(() =>
            WorkerRetryFeedbackPromptGuard.Validate(
                goal,
                task,
                package,
                WorkerContextPackageBuilder.CreateReceipt(package),
                promptPath));

        Assert.Equal(WorkerRetryFeedbackPromptGuard.ErrorCode, error.ErrorCode);
        Assert.Null(task.LastDispatch);
        Assert.Null(task.LastProcess);
    }

    [Xunit.Theory]
    [Xunit.InlineData("preparation")]
    [Xunit.InlineData("rendering")]
    public void UndefinedDeliveryModeIsRejectedBeforePreparationOrRendering(string operation)
    {
        var bytes = Encoding.UTF8.GetBytes("complete authoritative bytes");
        Action action = () =>
        {
            var artifact = WorkerContextArtifact.Create(
                new LogicalArtifactIdentity("instructions/invalid-mode.md"),
                ContextArtifactKind.OperatorInstructions,
                bytes,
                [AgentRole.Developer],
                (ContextDeliveryMode)42,
                ContextContractVersion.V1);

            if (operation == "preparation")
            {
                _ = new WorkerContextPackageBuilder().Prepare(
                    AgentRole.Developer,
                    Path.GetTempPath(),
                    [artifact]);
            }
            else
            {
                _ = WorkerContextPackageBuilder.RenderArtifact(artifact);
            }
        };

        var error = Assert.Throws<ArgumentOutOfRangeException>(action);

        Assert.Equal("deliveryMode", error.ParamName);
    }

    [Xunit.Theory]
    [Xunit.InlineData("final newline\n")]
    [Xunit.InlineData("non-ASCII café 漢字 e\u0301\0delimiter\r\n")]
    [Xunit.InlineData("embedded\0delimiter\n")]
    public void InlineFullRecoversExactUtf8Bytes(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var artifact = Artifact("instructions/task.md", bytes, ContextDeliveryMode.InlineFull);
        var package = new WorkerContextPackageBuilder().Prepare(AgentRole.Developer, Path.GetTempPath(), [artifact]);
        var rendered = WorkerContextPackageBuilder.Render(package);
        var encoded = WorkerContextInlinePayloadFixture.ReadText(rendered, artifact.Identity.Value);

        var recovered = Encoding.UTF8.GetBytes(encoded);

        Assert.Equal(bytes, recovered);
        Assert.Equal(artifact.ContentHash, WorkerContextArtifact.Hash(recovered));
        Assert.Equal(1, Count(rendered, "identity=instructions/task.md"));
        Assert.DoesNotContain("MANDATORY READ: identity=instructions/task.md", rendered, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void StructuralCoverageUnicodeIdentityReconcilesAndMissingControlStaysRed()
    {
        const string unicodeIdentity =
            "WorkerContextPackageTests.InlineFullRecoversExactUtf8Bytes(content: \"non-ASCII café 漢字 e\u0301\\0delimiter\\r\\n\")";
        const string genuinelyUnexecuted =
            "WorkerContextPackageTests.InlineFullUsesBase64ForInvalidUtf8WithoutChangingBytes";
        var trx = WriteCoverageTrx(unicodeIdentity);
        try
        {
            var covered = TestCoverageInvariant.Evaluate(
                new HashSet<string>([unicodeIdentity], StringComparer.OrdinalIgnoreCase),
                [new TestPartitionCoverage("focused", true, [trx])]);

            Assert.True(covered.Passed, covered.Summary);
            Assert.Empty(covered.MissingTests);

            var filteredOut = TestCoverageInvariant.Evaluate(
                new HashSet<string>([unicodeIdentity, genuinelyUnexecuted], StringComparer.OrdinalIgnoreCase),
                [new TestPartitionCoverage("focused", true, [trx])]);

            Assert.False(filteredOut.Passed);
            Assert.Equal([genuinelyUnexecuted], filteredOut.MissingTests);
            Assert.Contains("executed=1, recorded=1, missing=1", filteredOut.Summary, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(trx);
        }
    }

    [Xunit.Fact]
    public void StructuralCoverageMismatchKeepsBothIdentityForms()
    {
        const string discovered =
            "WorkerContextPackageTests.InlineFullRecoversExactUtf8Bytes(content: \"non-ASCII café ?? e'\\0delimiter\\r\\n\")";
        const string executed =
            "WorkerContextPackageTests.InlineFullRecoversExactUtf8Bytes(content: \"non-ASCII café 漢字 e\u0301\\0delimiter\\r\\n\")";
        const string closerButUnrelatedClass =
            "W0rkerContextPackageTests.InlineFullRecoversExactUtf8Bytes(content: \"non-ASCII café ?? e'\\0delimiter\\r\\n\")";
        var trx = WriteCoverageTrx(executed);
        var unrelatedTrx = WriteCoverageTrx(closerButUnrelatedClass);
        try
        {
            var result = TestCoverageInvariant.Evaluate(
                new HashSet<string>([discovered], StringComparer.OrdinalIgnoreCase),
                [new TestPartitionCoverage("focused", true, [trx, unrelatedTrx])]);

            Assert.False(result.Passed);
            var mismatch = Assert.Single(result.IdentityMismatches!);
            Assert.Equal(discovered, mismatch.Discovered);
            Assert.Equal(executed, mismatch.Executed);
        }
        finally
        {
            File.Delete(trx);
            File.Delete(unrelatedTrx);
        }
    }

    [Xunit.Fact]
    public void DiscoveryCaptureForcesUtf8BeforeMtpStarts()
    {
        var startInfo = BuildUtf8DiscoveryProcessStartInfo(
            ["dotnet", "tests.dll", "--list-tests", "json"],
            Path.GetTempPath(),
            @"\\.\pipe\utf8-discovery-out",
            @"\\.\pipe\utf8-discovery-err");

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("(chcp 65001 > nul &&", startInfo.Arguments, StringComparison.Ordinal);
            Assert.Contains(") > ", startInfo.Arguments, StringComparison.Ordinal);
            Assert.Contains("2> ", startInfo.Arguments, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("chcp", startInfo.ArgumentList.Last(), StringComparison.Ordinal);
        }
    }

    [Xunit.Fact(Skip = "Requires Windows.", SkipUnless = nameof(IsWindows))]
    public async Task Utf8DiscoveryCapturePreservesUnicodeBytesThroughOwnedNamedPipes()
    {
        const string expectedIdentity =
            "Utf8DiscoveryProbeTests.PreservesParameterizedUnicodeIdentity(content: \"non-ASCII café 漢字 e\u0301\\0delimiter\\r\\n\")";
        var dotnetHost = ResolveDotnetHostPath();
        var probeAssembly = ResolveRealProcessShardProbeAssembly();
        Xunit.Assert.Equal(
            $"{RealProcessShardProbeProjectName}.dll",
            Path.GetFileName(probeAssembly),
            ignoreCase: true);
        Xunit.Assert.DoesNotContain(
            InfrastructureTestProjectName,
            Path.GetFileName(probeAssembly),
            StringComparison.OrdinalIgnoreCase);
        var stdoutPipeName = $"mcg-utf8-discovery-{Guid.NewGuid():N}-out";
        var stderrPipeName = $"mcg-utf8-discovery-{Guid.NewGuid():N}-err";
        await using var stdoutPipe = new System.IO.Pipes.NamedPipeServerStream(
            stdoutPipeName,
            System.IO.Pipes.PipeDirection.In,
            1,
            System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous);
        await using var stderrPipe = new System.IO.Pipes.NamedPipeServerStream(
            stderrPipeName,
            System.IO.Pipes.PipeDirection.In,
            1,
            System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous);
        var stdoutConnection = stdoutPipe.WaitForConnectionAsync();
        var stderrConnection = stderrPipe.WaitForConnectionAsync();
        var stdoutDrain = ConnectAndReadAsync(stdoutPipe, stdoutConnection);
        var stderrDrain = ConnectAndReadAsync(stderrPipe, stderrConnection);
        var startInfo = BuildUtf8DiscoveryProcessStartInfo(
            [
                dotnetHost,
                probeAssembly,
                "--no-ansi",
                "--progress",
                "off",
                "--list-tests",
                "json",
                "--filter-class",
                "*Utf8DiscoveryProbeTests*"
            ],
            Path.GetDirectoryName(probeAssembly)!,
            $@"\\.\pipe\{stdoutPipeName}",
            $@"\\.\pipe\{stderrPipeName}");
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start UTF-8 discovery capture process.");
        try
        {
            await Task.WhenAll(stdoutConnection, stderrConnection)
                .WaitAsync(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(10));
            var captures = await Task.WhenAll(stdoutDrain, stderrDrain)
                .WaitAsync(TimeSpan.FromSeconds(30));

            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var output = strictUtf8.GetString(captures[0]);
            var error = strictUtf8.GetString(captures[1]);
            Xunit.Assert.True(process.ExitCode == 0, $"Discovery exited {process.ExitCode}: {error}");
            var discovery = TestCoverageInvariant.ParseDiscovery(output, bareTestList: true);
            Xunit.Assert.Contains(expectedIdentity, discovery.Tests);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        static async Task<byte[]> ConnectAndReadAsync(Stream pipe, Task connection)
        {
            await connection;
            using var capture = new MemoryStream();
            await pipe.CopyToAsync(capture);
            return capture.ToArray();
        }
    }

    [Xunit.Fact]
    public void RealProcessShardProbeAssemblyResolutionRejectsMissingArtifact()
    {
        var missingPath = Path.Combine(
            Path.GetTempPath(),
            $"mcg-missing-probe-{Guid.NewGuid():N}",
            $"{RealProcessShardProbeProjectName}.dll");

        var error = Xunit.Assert.Throws<FileNotFoundException>(
            () => ResolveRealProcessShardProbeAssembly([missingPath]));

        Xunit.Assert.Contains("Missing prebuilt MTP probe assembly", error.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains(missingPath, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void RealProcessShardProbeAssemblyResolutionRejectsAmbiguousArtifacts()
    {
        var root = CreateTempDirectory();
        var first = Path.Combine(root, "first", $"{RealProcessShardProbeProjectName}.dll");
        var second = Path.Combine(root, "second", $"{RealProcessShardProbeProjectName}.dll");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(first)!);
            Directory.CreateDirectory(Path.GetDirectoryName(second)!);
            File.WriteAllText(first, string.Empty);
            File.WriteAllText(second, string.Empty);

            var error = Xunit.Assert.Throws<InvalidOperationException>(
                () => ResolveRealProcessShardProbeAssembly([first, second]));

            Xunit.Assert.Contains("Ambiguous prebuilt MTP probe assemblies", error.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains(first, error.Message, StringComparison.OrdinalIgnoreCase);
            Xunit.Assert.Contains(second, error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void RealProcessShardProbeAssemblyCandidatesPreferIsolatedSiblingOverRepositoryFallback()
    {
        var root = CreateTempDirectory();
        try
        {
            var infrastructureOutput = Path.Combine(
                root,
                "artifacts",
                "bin",
                InfrastructureTestProjectName,
                "debug");

            var candidate = Xunit.Assert.Single(
                BuildRealProcessShardProbeAssemblyCandidates(infrastructureOutput, root));

            Xunit.Assert.Equal(
                Path.Combine(
                    root,
                    "artifacts",
                    "bin",
                    RealProcessShardProbeProjectName,
                    "debug",
                    $"{RealProcessShardProbeProjectName}.dll"),
                candidate,
                ignoreCase: true);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    private static ProcessStartInfo BuildUtf8DiscoveryProcessStartInfo(
        string[] command,
        string workingDirectory,
        string stdoutPipePath,
        string stderrPipePath) =>
        GoalAcceptanceVerifierCaptureCustody.BuildAcceptanceProcessStartInfo(
            command,
            workingDirectory,
            stdoutPipePath,
            stderrPipePath,
            forceUtf8ConsoleOutput: true);

    private static string ResolveRealProcessShardProbeAssembly(IReadOnlyList<string>? candidates = null)
    {
        if (candidates is null)
        {
            var configuration = typeof(WorkerContextPackageTests).Assembly
                .GetCustomAttribute<AssemblyConfigurationAttribute>()!
                .Configuration;
            var assemblyName = RealProcessShardProbeProjectName + ".dll";
            var location = TestBuildOutputLocator.Locate(
                RealProcessShardProbeProjectName, configuration, requiredFileName: assemblyName);
            candidates = BuildRealProcessShardProbeAssemblyCandidates()
                .Concat(location.TriedPaths.Select(path => Path.Combine(path, assemblyName))).ToArray();
        }
        var candidatePaths = candidates
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var existingPaths = candidatePaths.Where(File.Exists).ToArray();
        return existingPaths.Length switch
        {
            1 => existingPaths[0],
            0 => throw new FileNotFoundException(
                $"Missing prebuilt MTP probe assembly. Checked: {string.Join(", ", candidatePaths)}"),
            _ => throw new InvalidOperationException(
                $"Ambiguous prebuilt MTP probe assemblies: {string.Join(", ", existingPaths)}")
        };
    }

    private static IReadOnlyList<string> BuildRealProcessShardProbeAssemblyCandidates(
        string? baseDirectory = null,
        string? repositoryRoot = null)
    {
        var infrastructureOutput = new DirectoryInfo(baseDirectory ?? AppContext.BaseDirectory);
        var configurationDirectory = infrastructureOutput.Name.Equals("net10.0", StringComparison.OrdinalIgnoreCase)
            ? infrastructureOutput.Parent
                ?? throw new InvalidOperationException("Infrastructure test output has no configuration directory.")
            : infrastructureOutput;
        var configuration = configurationDirectory.Name;
        var assemblyName = $"{RealProcessShardProbeProjectName}.dll";
        var isolatedProjectDirectory = configurationDirectory.Parent;
        if (isolatedProjectDirectory?.Name.Equals(InfrastructureTestProjectName, StringComparison.OrdinalIgnoreCase) == true &&
            isolatedProjectDirectory.Parent?.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) == true)
        {
            // The sibling probe belongs to this isolated test build; a repository output may be stale.
            return
            [
                Path.Combine(
                    isolatedProjectDirectory.Parent.FullName,
                    RealProcessShardProbeProjectName,
                    configuration,
                    assemblyName)
            ];
        }

        return
        [
            Path.Combine(
                repositoryRoot ?? InfrastructureTestSupport.FindRepositoryRoot(),
                "tests",
                InfrastructureTestProjectName,
                "Fixtures",
                "RealProcessShardProbe",
                "bin",
                configuration,
                "net10.0",
                assemblyName)
        ];
    }

    [Xunit.Fact]
    public void InlineFullUsesBase64ForInvalidUtf8WithoutChangingBytes()
    {
        byte[] bytes = [0xff, 0x00, 0xc3, 0x28, 0x0a];
        var package = new WorkerContextPackageBuilder().Prepare(
            AgentRole.Tester,
            Path.GetTempPath(),
            [Artifact("evidence/binary.bin", bytes, ContextDeliveryMode.InlineFull)]);
        var rendered = WorkerContextPackageBuilder.Render(package);

        var recovered = WorkerContextPackageBuilder.RecoverInlineBytes(rendered.Split(Environment.NewLine).Last(), "base64");

        Assert.Equal(bytes, recovered);
        Assert.Contains("encoding=base64", rendered, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void MandatoryFileIsVerifiedAndNamedWithIdentityAndHash()
    {
        var root = CreateTempDirectory();
        try
        {
            byte[][] cases =
            [
                [],
                Encoding.UTF8.GetBytes("final newline\n"),
                Encoding.UTF8.GetBytes("non-ASCII café 漢字 e\u0301\r\n"),
                [0x00, 0xff, 0xc3, 0x28, 0x0a]
            ];
            for (var index = 0; index < cases.Length; index++)
            {
                var bytes = cases[index];
                var relativePath = $"planner-plan-{index}.bin";
                File.WriteAllBytes(Path.Combine(root, relativePath), bytes);
                var identity = $"plans/planner-plan-{index}.bin";
                var artifact = Artifact(identity, bytes, ContextDeliveryMode.MandatoryFile, relativePath);

                var package = new WorkerContextPackageBuilder().Prepare(AgentRole.Developer, root, [artifact]);
                var rendered = WorkerContextPackageBuilder.Render(package);
                var recovered = File.ReadAllBytes(Path.Combine(root, relativePath));

                Assert.Equal(ContextDeliveryMode.MandatoryFile, Assert.Single(package.Artifacts).DeliveryMode);
                Assert.Contains($"MANDATORY READ: identity={identity}", rendered, StringComparison.Ordinal);
                Assert.Contains($"sha256={artifact.ContentHash}", rendered, StringComparison.Ordinal);
                Assert.Equal(bytes, recovered);
                Assert.Equal(artifact.ContentHash, WorkerContextArtifact.Hash(recovered));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(1)]
    [Xunit.InlineData(3)]
    public void MandatoryReadInstructionIsRenderedOncePerPackage(int artifactCount)
    {
        const string instruction = "The complete artifact remains readable at the path on demand. Normally report only this identity receipt and exact source locations; do not reproduce the artifact body on the happy path.";
        var root = CreateTempDirectory();
        try
        {
            var artifacts = new List<WorkerContextArtifact>();
            for (var index = 0; index < artifactCount; index++)
            {
                var path = $"evidence-{index}.md";
                var bytes = Encoding.UTF8.GetBytes($"Evidence {index}\n");
                File.WriteAllBytes(Path.Combine(root, path), bytes);
                artifacts.Add(Artifact($"context/{path}", bytes, ContextDeliveryMode.MandatoryFile, path));
            }

            var package = new WorkerContextPackageBuilder().Prepare(AgentRole.Developer, root, artifacts);
            var semanticId = WorkerContextPackageBuilder.ComputeSemanticPackageId(package.Artifacts);
            var rendered = WorkerContextPackageBuilder.Render(package);
            var lines = rendered.Split(Environment.NewLine);

            Assert.Equal(1, Count(rendered, instruction));
            Assert.Equal(instruction, lines[3]);
            Assert.Equal(semanticId, package.SemanticPackageId);
            Assert.Equal($"Semantic package identity (attestation/cache only; not delivery proof): {semanticId}", lines[2]);
            Assert.Equal(artifactCount, package.Artifacts.Count);
            foreach (var artifact in package.Artifacts)
            {
                Assert.Contains(
                    $"MANDATORY READ: identity={artifact.Identity.Value}; purpose={artifact.Kind}; path={artifact.MandatoryRelativePath}; bytes={artifact.AuthoritativeByteCount}; sha256={artifact.ContentHash}; contract={artifact.ContractVersion.Value}; validation=verified.",
                    lines);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void PackageWithoutMandatoryFileArtifactRendersNoMandatoryReadInstruction()
    {
        const string instruction = "The complete artifact remains readable at the path on demand. Normally report only this identity receipt and exact source locations; do not reproduce the artifact body on the happy path.";
        var root = CreateTempDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("On-demand evidence\n");
            File.WriteAllBytes(Path.Combine(root, "evidence.md"), bytes);
            var package = new WorkerContextPackageBuilder().Prepare(AgentRole.Developer, root,
            [
                Artifact("brief/current.md", Encoding.UTF8.GetBytes("Inline brief"), ContextDeliveryMode.InlineFull),
                Artifact("context/evidence.md", bytes, ContextDeliveryMode.OnDemandFile, "evidence.md"),
                Artifact("prior/evidence.md", bytes, ContextDeliveryMode.HistoricalFile, "evidence.md")
            ]);

            var rendered = WorkerContextPackageBuilder.Render(package);

            Assert.Equal(0, Count(rendered, instruction));
            Assert.Contains("INLINE FULL: identity=brief/current.md", rendered, StringComparison.Ordinal);
            Assert.Contains("ON-DEMAND ATTESTATION: identity=context/evidence.md", rendered, StringComparison.Ordinal);
            Assert.DoesNotContain("prior/evidence.md", rendered, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void MandatoryFile_LargeArtifact_RendersBoundedReceipt()
    {
        var root = CreateTempDirectory();
        try
        {
            const string sentinel = "LARGE-UNIQUE-SENTINEL-e4e14983";
            var body = string.Concat(Enumerable.Repeat(sentinel + Environment.NewLine, 4096));
            var bytes = Encoding.UTF8.GetBytes(body);
            const string relativePath = "typed/context/large-evidence.md";
            var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, bytes);
            var artifact = Artifact(
                "context/large-evidence.md",
                bytes,
                ContextDeliveryMode.MandatoryFile,
                relativePath);

            var package = new WorkerContextPackageBuilder().Prepare(AgentRole.Developer, root, [artifact]);
            var rendered = WorkerContextPackageBuilder.Render(package);

            Assert.Contains("purpose=RegisteredContext", rendered, StringComparison.Ordinal);
            Assert.Contains("identity=context/large-evidence.md", rendered, StringComparison.Ordinal);
            Assert.Contains($"path={relativePath}", rendered, StringComparison.Ordinal);
            Assert.Contains($"bytes={bytes.Length}", rendered, StringComparison.Ordinal);
            Assert.Contains("validation=verified", rendered, StringComparison.Ordinal);
            Assert.Contains($"sha256={artifact.ContentHash}", rendered, StringComparison.Ordinal);
            Assert.Contains("contract=1", rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinel, rendered, StringComparison.Ordinal);
            Assert.Equal(bytes, File.ReadAllBytes(fullPath));
            var receipt = WorkerContextPackageBuilder.CreateReceipt(package);
            Assert.Equal(artifact.Kind, Assert.Single(receipt.Sections).ArtifactKind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void InvalidMandatoryFile_RecoversVerifiedBytesWithoutInlining()
    {
        var root = CreateTempDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("authoritative fallback\n");
            var mandatory = Artifact("research/research-notes.md", bytes, ContextDeliveryMode.MandatoryFile, "missing.md");
            var builder = new WorkerContextPackageBuilder();

            var package = builder.Prepare(AgentRole.Reviewer, root, [mandatory]);
            var effective = Assert.Single(package.Artifacts);
            Assert.Equal(ContextDeliveryMode.MandatoryFile, effective.DeliveryMode);
            Assert.Equal("missing", effective.FallbackReason);
            Assert.StartsWith(".orchestrator-context/recovered/", effective.MandatoryRelativePath, StringComparison.Ordinal);
            var rendered = WorkerContextPackageBuilder.Render(package);
            Assert.Contains("validation=recovered", rendered, StringComparison.Ordinal);
            Assert.Contains("problem_excerpt=missing", rendered, StringComparison.Ordinal);
            Assert.DoesNotContain("authoritative fallback", rendered, StringComparison.Ordinal);
            Assert.Equal(bytes, Recover(root, effective));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void InvalidMandatoryFileWithoutAuthoritativeBytesFailsClosed()
    {
        var hash = WorkerContextArtifact.Hash(Encoding.UTF8.GetBytes("unavailable"));
        var pointer = WorkerContextArtifact.Create(
            new LogicalArtifactIdentity("prior/task-evidence.md"),
            ContextArtifactKind.PriorTaskEvidence,
            null,
            AllRoles,
            ContextDeliveryMode.MandatoryFile,
            ContextContractVersion.V1,
            "missing.md",
            hash);

        var error = Assert.Throws<WorkerContextPreparationException>(() =>
            new WorkerContextPackageBuilder().Prepare(AgentRole.Reviewer, Path.GetTempPath(), [pointer]));

        Assert.Equal("missing", error.Reason);
    }

    [Xunit.Fact]
    public void SemanticIdentityIsOrderRootAndTimestampIndependentAndChangesForEveryTupleField()
    {
        var builder = new WorkerContextPackageBuilder();
        var first = Artifact("a/context.md", Encoding.UTF8.GetBytes("same"), ContextDeliveryMode.InlineFull);
        var second = Artifact("b/context.md", Encoding.UTF8.GetBytes("other"), ContextDeliveryMode.InlineFull);
        var package = builder.Prepare(AgentRole.Developer, Path.Combine(Path.GetTempPath(), "root-a"), [first, second]);
        var reordered = builder.Prepare(AgentRole.Developer, Path.Combine(Path.GetTempPath(), "root-b"), [second, first]);

        Assert.Equal(package.SemanticPackageId, reordered.SemanticPackageId);
        Assert.StartsWith("ctxpkg-v1-sha256:", package.SemanticPackageId, StringComparison.Ordinal);
        Assert.NotEqual(package.SemanticPackageId, builder.Prepare(AgentRole.Developer, Path.GetTempPath(), [Artifact("a/context.md", Encoding.UTF8.GetBytes("changed"), ContextDeliveryMode.InlineFull), second]).SemanticPackageId);
        Assert.NotEqual(package.SemanticPackageId, builder.Prepare(AgentRole.Developer, Path.GetTempPath(), [Artifact("renamed/context.md", Encoding.UTF8.GetBytes("same"), ContextDeliveryMode.InlineFull), second]).SemanticPackageId);
        Assert.NotEqual(package.SemanticPackageId, builder.Prepare(AgentRole.Developer, Path.GetTempPath(), [WorkerContextArtifact.Create(first.Identity, first.Kind, first.AuthoritativeBytes, [AgentRole.Developer], first.DeliveryMode, first.ContractVersion), second]).SemanticPackageId);
        Assert.NotEqual(
            package.SemanticPackageId,
            WorkerContextPackageBuilder.ComputeSemanticPackageId(
            [
                WorkerContextArtifact.Create(
                    first.Identity,
                    ContextArtifactKind.RegisteredContext,
                    first.AuthoritativeBytes,
                    first.RoleVisibility,
                    ContextDeliveryMode.MandatoryFile,
                    first.ContractVersion,
                    "context.md"),
                second
            ]));
        Assert.NotEqual(
            package.SemanticPackageId,
            WorkerContextPackageBuilder.ComputeSemanticPackageId(
            [
                WorkerContextArtifact.Create(
                    first.Identity,
                    first.Kind,
                    first.AuthoritativeBytes,
                    first.RoleVisibility,
                    ContextDeliveryMode.InlineFull,
                    new ContextContractVersion(2)),
                second
            ]));
    }

    [Xunit.Fact(DisplayName = "BuildContextPackage_reviewer_materializes_complete_large_changed_and_conflict_scopes")]
    public void BuildContextPackageReviewerMaterializesCompleteLargeChangedAndConflictScopes()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            WriteEmptyRegistry(contextDirectory);
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Review every changed path.", AgentRole.Reviewer);
            var goal = kernel.CreateGoal("Preserve complete reviewer scope", [task]);
            var changedPaths = Enumerable.Range(0, WorkerGitContext.ReviewerChangedFilePromptMaxFiles + 1)
                .Select(index => $"src/changed-{index:D3}-✓.cs")
                .ToArray();
            var conflictPaths = Enumerable.Range(0, WorkerGitContext.ReviewerChangedFilePromptMaxFiles + 2)
                .Select(index => $"src/conflict-{index:D3}-漢.cs")
                .ToArray();
            var brief = kernel.BuildTaskBriefSource(
                goal.Id, task.Id, workingDirectory: root, contextDirectory: contextDirectory,
                reviewerScopeChangedFiles: changedPaths, reviewerScopeMergeBase: new string('a', 40),
                reviewerScopeTotalChangedFileCount: changedPaths.Length, reviewerMergeTreeClean: false,
                reviewerMergeTreeConflictPaths: conflictPaths, reviewerMergeTreeTotalConflictPathCount: conflictPaths.Length);
            var preview = Assert.Single(brief.Segments, segment => segment.ReviewerChangedFiles is not null);
            Assert.Contains($"- {changedPaths[0]}", preview.Lines);

            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                brief,
                reviewerScopeChangedFiles: changedPaths,
                reviewerScopeMergeBase: new string('a', 40),
                reviewerScopeTotalChangedFileCount: changedPaths.Length,
                reviewerMergeTreeClean: false,
                reviewerMergeTreeConflictPaths: conflictPaths,
                reviewerMergeTreeTotalConflictPathCount: conflictPaths.Length);

            var changedArtifact = Assert.Single(package.Artifacts.Where(artifact =>
                artifact.Identity.Value == "reviewer/changed-files.v1.json"));
            var conflictArtifact = Assert.Single(package.Artifacts.Where(artifact =>
                artifact.Identity.Value == "reviewer/merge-conflict-paths.v1.json"));
            Assert.Equal(ContextDeliveryMode.MandatoryFile, changedArtifact.DeliveryMode);
            Assert.Equal(ContextDeliveryMode.MandatoryFile, conflictArtifact.DeliveryMode);
            var changedBytes = Recover(root, changedArtifact);
            var conflictBytes = Recover(root, conflictArtifact);
            Assert.Equal(changedArtifact.ContentHash, WorkerContextArtifact.Hash(changedBytes));
            Assert.Equal(conflictArtifact.ContentHash, WorkerContextArtifact.Hash(conflictBytes));
            using var changedDocument = System.Text.Json.JsonDocument.Parse(changedBytes);
            using var conflictDocument = System.Text.Json.JsonDocument.Parse(conflictBytes);
            var recoveredChangedPaths = changedDocument.RootElement.GetProperty("Paths")
                .EnumerateArray()
                .Select(path => path.GetString())
                .ToArray();
            var recoveredConflictPaths = conflictDocument.RootElement.GetProperty("Paths")
                .EnumerateArray()
                .Select(path => path.GetString())
                .ToArray();
            Assert.Equal(changedPaths, recoveredChangedPaths);
            Assert.Equal(conflictPaths, recoveredConflictPaths);

            var rendered = WorkerContextPackageBuilder.Render(package);
            Assert.Contains(
                $"MANDATORY READ: identity={changedArtifact.Identity.Value}; purpose={changedArtifact.Kind}; path={changedArtifact.MandatoryRelativePath}; bytes={changedArtifact.AuthoritativeByteCount}; sha256={changedArtifact.ContentHash}",
                rendered,
                StringComparison.Ordinal);
            Assert.Contains(
                $"MANDATORY READ: identity={conflictArtifact.Identity.Value}; purpose={conflictArtifact.Kind}; path={conflictArtifact.MandatoryRelativePath}; bytes={conflictArtifact.AuthoritativeByteCount}; sha256={conflictArtifact.ContentHash}",
                rendered,
                StringComparison.Ordinal);
            Assert.Contains($"Changed files: {changedPaths.Length}; complete path list", rendered, StringComparison.Ordinal);
            Assert.Contains($"Conflicting paths: {conflictPaths.Length}; complete path list", rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(changedPaths[0], rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(changedPaths[^1], rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(conflictPaths[0], rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(conflictPaths[^1], rendered, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void UnchangedValidatedMandatoryArtifactBecomesOnDemandUntilItsHashChanges()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            Directory.CreateDirectory(contextDirectory);
            var artifactPath = Path.Combine(contextDirectory, "source-survey.md");
            var firstBytes = Encoding.UTF8.GetBytes("stable source survey");
            File.WriteAllBytes(artifactPath, firstBytes);
            void WriteRegistry(byte[] bytes) => File.WriteAllText(
                Path.Combine(contextDirectory, "artifact-registry.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    artifacts = new[]
                    {
                        new
                        {
                            path = "source-survey.md",
                            exists = true,
                            sha256 = WorkerContextArtifact.Hash(bytes),
                            roleVisibility = new[] { "Developer" },
                            hashVerified = true
                        }
                    }
                }));
            WriteRegistry(firstBytes);
            var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
            var goal = new AgentOrchestratorKernel().CreateGoal("Use idempotent context", [task]);
            var brief = BriefFor(goal, task, "implement");

            var first = WorkerProfileDispatcher.BuildContextPackage(goal, task, root, contextDirectory, brief);
            var firstArtifact = Assert.Single(first.Artifacts, artifact => artifact.Identity.Value == "context/source-survey.md");
            Assert.Equal(ContextDeliveryMode.MandatoryFile, firstArtifact.DeliveryMode);

            var unvalidatedRetry = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                brief,
                priorContextPackageReceipt: WorkerContextPackageBuilder.CreateReceipt(first));
            Assert.Equal(
                ContextDeliveryMode.MandatoryFile,
                Assert.Single(unvalidatedRetry.Artifacts, artifact => artifact.Identity.Value == "context/source-survey.md").DeliveryMode);

            var second = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                brief,
                priorContextPackageReceipt: WorkerContextPackageBuilder.CreateReceipt(first).WithValidatedContext());
            var secondArtifact = Assert.Single(second.Artifacts, artifact => artifact.Identity.Value == "context/source-survey.md");
            Assert.Equal(ContextDeliveryMode.OnDemandFile, secondArtifact.DeliveryMode);
            var secondRendered = WorkerContextPackageBuilder.Render(second);
            Assert.Contains(
                $"ON-DEMAND ATTESTATION: identity=context/source-survey.md; purpose={secondArtifact.Kind}; path={secondArtifact.MandatoryRelativePath}; bytes={secondArtifact.AuthoritativeByteCount}; sha256={secondArtifact.ContentHash}",
                secondRendered,
                StringComparison.Ordinal);
            Assert.DoesNotContain("stable source survey", secondRendered, StringComparison.Ordinal);

            var changedBytes = Encoding.UTF8.GetBytes("changed source survey");
            File.WriteAllBytes(artifactPath, changedBytes);
            WriteRegistry(changedBytes);
            var changed = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                brief,
                priorContextPackageReceipt: WorkerContextPackageBuilder.CreateReceipt(first).WithValidatedContext());
            var changedArtifact = Assert.Single(changed.Artifacts, artifact => artifact.Identity.Value == "context/source-survey.md");
            Assert.Equal(ContextDeliveryMode.MandatoryFile, changedArtifact.DeliveryMode);
            Assert.Contains("MANDATORY READ: identity=context/source-survey.md", WorkerContextPackageBuilder.Render(changed), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void CodexDispatchUsesRegistryPolicyWhenRepositoryHasNoWorkerPolicy()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            Directory.CreateDirectory(contextDirectory);
            var policyPath = Path.Combine(contextDirectory, "AGENTS.md");
            const string sentinel = "REGISTRY_POLICY_SENTINEL";
            var policyBytes = Encoding.UTF8.GetBytes(sentinel);
            File.WriteAllBytes(policyPath, policyBytes);
            WriteRepositoryPolicyRegistry(contextDirectory, policyBytes);
            var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
            var goal = new AgentOrchestratorKernel().CreateGoal("Deliver policy safely", [task]);
            var brief = BriefFor(goal, task, "implement");
            var codex = WorkerProfileCatalog.Default().GetRequired("codex-cli");
            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal, task, root, contextDirectory, brief, workerProfile: codex);
            var artifact = Assert.Single(package.Artifacts, candidate => candidate.Identity.Value == "context/AGENTS.md");
            Assert.Equal(ContextDeliveryMode.InlineFull, artifact.DeliveryMode);
            Assert.Contains(sentinel, WorkerContextPackageBuilder.Render(package), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(ProviderKind.OpenAICodexCli, false)]
    [Xunit.InlineData(ProviderKind.OpenAICodexCli, true)]
    [Xunit.InlineData(ProviderKind.OpenAICodexLuna, false)]
    [Xunit.InlineData(ProviderKind.OpenAICodexLuna, true)]
    public void CodexDeveloperDispatchDeliversWorkerPolicyOnceWithoutRootAgents(
        ProviderKind providerKind, bool reducedDeveloperPackage)
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            Directory.CreateDirectory(contextDirectory);
            const string rootSentinel = "ROOT_AGENTS_SENTINEL";
            const string workerSentinel = "WORKER_POLICY_SENTINEL";
            var rootPolicy = Encoding.UTF8.GetBytes($"# Repository policy\n\n{rootSentinel}\n");
            var workerPolicy = Encoding.UTF8.GetBytes($"## Worker policy\n\n{workerSentinel}\n");
            File.WriteAllBytes(Path.Combine(root, "AGENTS.md"), rootPolicy);
            File.WriteAllBytes(Path.Combine(contextDirectory, "AGENTS.md"), rootPolicy);
            WriteRepositoryPolicyRegistry(contextDirectory, rootPolicy);
            Directory.CreateDirectory(Path.Combine(root, "docs"));
            File.WriteAllBytes(Path.Combine(root, "docs", "worker-policy.md"), workerPolicy);

            var provider = WorkerProviderCatalog.Default().Resolve(providerKind);
            var profile = WorkerProfileCatalog.Default().GetRequired(provider.ProfileName);
            Assert.True(profile.HasCompleteRepositoryPolicySuppressionContract);
            var command = WorkerProfileDispatcher.BuildDispatchCommandTemplate(
                profile, providerKind, new Dictionary<string, string?>
                {
                    ["subscriptionModelName"] = "worker-model",
                    ["subscriptionReasoningEffort"] = "high",
                    ["sandboxMode"] = "workspace-write",
                    ["workingDirectory"] = root
                });
            Assert.Matches(@"(?:^| )-c project_doc_max_bytes=0(?: |$)", command);
            Assert.DoesNotMatch(@"project_doc_max_bytes=0*[1-9]", command);

            var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
            var goal = new AgentOrchestratorKernel().CreateGoal("Replace repository guidance", [task]);
            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal, task, root, contextDirectory, BriefFor(goal, task, "implement"),
                workerProfile: profile, reducedDeveloperPackage: reducedDeveloperPackage);
            Assert.DoesNotContain(package.Artifacts, artifact => artifact.Identity.Value == "context/AGENTS.md");
            var policy = Assert.Single(package.Artifacts, artifact => artifact.Identity.Value == "policy/worker-policy.md");
            Assert.Equal(ContextDeliveryMode.InlineFull, policy.DeliveryMode);
            Assert.Equal(workerPolicy, policy.AuthoritativeBytes);
            var rendered = WorkerContextPackageBuilder.Render(package);
            Assert.DoesNotContain(rootSentinel, rendered, StringComparison.Ordinal);
            Assert.Equal(2, rendered.Split(workerSentinel, StringSplitOptions.None).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void CodexIdeationDispatchIncludesWorkerPolicyInLegacyBrief()
    {
        var root = CreateTempDirectory();
        try
        {
            const string workerSentinel = "WORKER_POLICY_SENTINEL";
            const string rootSentinel = "ROOT_AGENTS_SENTINEL";
            Directory.CreateDirectory(Path.Combine(root, "docs"));
            File.WriteAllText(Path.Combine(root, "docs", "worker-policy.md"), workerSentinel);
            File.WriteAllText(Path.Combine(root, "AGENTS.md"), rootSentinel);
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Propose an improvement", AgentRole.Ideation);
            var goal = kernel.CreateGoal("Retain guidance for ideation", [task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);

            var prepared = WorkerProfileDispatcher.PrepareTask(
                kernel, goal, task, WorkerProfileCatalog.Default().GetRequired("codex-cli"),
                Path.Combine(root, "prompts"), root, DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
                variables: new Dictionary<string, string?>
                {
                    ["subscriptionModelName"] = AgentCatalog.OpenAiSolSubscriptionModelAlias,
                    ["subscriptionReasoningEffort"] = "high"
                },
                providerName: "OpenAI", modelName: AgentCatalog.OpenAiSolSubscriptionModelAlias,
                integrationBranch: "main");

            var dispatch = Assert.IsType<TaskDispatchRecord>(prepared.Task.LastDispatch);
            Assert.Null(dispatch.ContextPackageReceipt);
            Assert.Contains("-c project_doc_max_bytes=0 ", dispatch.Command, StringComparison.Ordinal);
            var prompt = File.ReadAllText(prepared.PromptPath);
            Assert.DoesNotContain(rootSentinel, prompt, StringComparison.Ordinal);
            Assert.Equal(2, prompt.Split(workerSentinel, StringSplitOptions.None).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteRepositoryPolicyRegistry(string contextDirectory, byte[] policyBytes) =>
        File.WriteAllText(Path.Combine(contextDirectory, "artifact-registry.json"), JsonSerializer.Serialize(new
        {
            artifacts = new[]
            {
                new
                {
                    path = "AGENTS.md",
                    exists = true,
                    sha256 = WorkerContextArtifact.Hash(policyBytes),
                    roleVisibility = new[] { "Developer" },
                    hashVerified = true
                }
            }
        }));

    [Xunit.Fact(DisplayName = "BuildContextPackage_reviewer_rejects_capped_scope_without_complete_mandatory_bytes")]
    public void BuildContextPackageReviewerRejectsCappedScopeWithoutCompleteMandatoryBytes()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            WriteEmptyRegistry(contextDirectory);
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Review every changed path.", AgentRole.Reviewer);
            var goal = kernel.CreateGoal("Reject incomplete reviewer scope", [task]);
            var cappedPreview = Enumerable.Range(0, WorkerGitContext.ReviewerChangedFilePromptMaxFiles)
                .Select(index => $"src/changed-{index:D3}.cs")
                .ToArray();

            var error = Assert.Throws<WorkerContextPreparationException>(() =>
                WorkerProfileDispatcher.BuildContextPackage(
                    goal,
                    task,
                    root,
                    contextDirectory,
                    BriefFor(goal, task, "review complete scope"),
                    reviewerScopeChangedFiles: cappedPreview,
                    reviewerScopeMergeBase: new string('a', 40),
                    reviewerScopeTotalChangedFileCount: cappedPreview.Length + 1,
                    reviewerMergeTreeClean: true,
                    reviewerMergeTreeConflictPaths: [],
                    reviewerMergeTreeTotalConflictPathCount: 0));

            Assert.Equal("reviewer-scope-incomplete", error.Reason);
            Assert.Equal("reviewer/changed-files.v1.json", error.Identity.Value);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void ReviewFindingHistoryKeepsOneCanonicalEntryPerStableId()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            WriteEmptyRegistry(contextDirectory);
            var firstTask = new TaskSpec(TaskId.New(), "First review", AgentRole.Reviewer);
            var secondTask = new TaskSpec(TaskId.New(), "Second review", AgentRole.Reviewer);
            var kernel = new AgentOrchestratorKernel();
            var goal = kernel.CreateGoal("Deduplicate only exact review snapshots", [firstTask, secondTask]);

            static TaskVerificationRecord Verification(string fingerprint) => new(
                "review",
                ".",
                0,
                "review complete",
                string.Empty,
                DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
                MergedReviewFindings:
                [
                    new ReviewFinding(
                        "stable-finding",
                        ReviewFindingState.Open,
                        new ReviewFindingLocation("src/One.cs", "One.Run"),
                        "finding description")
                ],
                FindingEvidenceReceipts:
                [
                    new FindingEvidenceReceipt(
                        $"receipt-{fingerprint}",
                        "candidate-sha",
                        new FindingEvidenceRequest(
                            [new FindingEvidenceSelection("tests/Tests.csproj", "Tests.One")]),
                        true,
                        true,
                        "receipt summary",
                        FindingRoundFingerprint: fingerprint)
                ],
                FullStandardOutput: "review complete",
                FullStandardError: string.Empty);

            kernel.RecordTaskVerification(goal.Id, firstTask.Id, Verification("round-one"));
            kernel.RecordTaskVerification(goal.Id, firstTask.Id, Verification("round-one"));
            kernel.RecordTaskVerification(goal.Id, firstTask.Id, Verification("round-two"));
            kernel.RecordTaskVerification(goal.Id, secondTask.Id, Verification("round-one"));

            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                secondTask,
                root,
                contextDirectory,
                BriefFor(goal, secondTask, "inspect review history"));

            var historyArtifact = Assert.Single(package.Artifacts.Where(candidate =>
                candidate.Identity.Value == "goal/review-finding-history.json"));
            using var document = System.Text.Json.JsonDocument.Parse(Recover(root, historyArtifact));
            var entries = document.RootElement.GetProperty("findings").EnumerateArray().ToArray();
            var rounds = document.RootElement.GetProperty("rounds").EnumerateArray().ToArray();

            Assert.Single(entries);
            Assert.Equal("stable-finding", entries[0].GetProperty("stable_id").GetString());
            Assert.Single(rounds);
            Assert.All(rounds, round =>
            {
                var identity = round.GetProperty("body").GetProperty("logical_identity").GetString()!;
                var body = Assert.Single(package.Artifacts, artifact => artifact.Identity.Value == identity);
                using var bodyDocument = System.Text.Json.JsonDocument.Parse(Recover(root, body));
                Assert.Single(bodyDocument.RootElement.GetProperty("ReceiptBodies").EnumerateArray());
            });
            var receiptReferences = document.RootElement.GetProperty("receipt_bodies").EnumerateArray().ToArray();
            Assert.Single(receiptReferences);
            Assert.All(receiptReferences, reference =>
            {
                var identity = reference.GetProperty("logical_identity").GetString()!;
                var body = Assert.Single(package.Artifacts, artifact => artifact.Identity.Value == identity);
                Assert.Equal(reference.GetProperty("sha256").GetString(), body.ContentHash);
                _ = Recover(root, body);
            });
            var receipt = WorkerContextPackageBuilder.CreateReceipt(package);
            Assert.Equal(1, receipt.UniqueReviewFindingRoundCount);
            Assert.Equal(3, receipt.DuplicateReviewFindingRoundCount);
            Assert.Equal(
                4,
                receipt.UniqueReviewFindingRoundCount + receipt.DuplicateReviewFindingRoundCount);
            Assert.Equal(1, receipt.UniqueFindingEvidenceReceiptCount);
            Assert.Equal(3, receipt.DuplicateFindingEvidenceReceiptCount);
            Assert.True(receipt.RenderedPromptBytes > 0);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // These receipt tests are parallel-safe: each owns its temporary files and in-memory goal.
    [Xunit.Fact]
    public void ReviewReceiptPackagesCappedFailureDetailsWithOneEnrichedHash()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteEmptyRegistry(root);
            var path = Path.Combine(root, "failure.trx");
            var stackLines = Enumerable.Range(1, 15).Select(index => $"frame {index}").ToArray();
            WriteFailureTrx(path, "Tests.Failure", new string('m', 2500), string.Join("\r\n", stackLines));
            var receipt = RedFailureReceipt([path], ["Tests.Failure", "Tests.Missing", "Tests.Failure"]);
            var (goal, task) = GoalWithFailureReceipts(receipt, receipt);

            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal, task, root, root, BriefFor(goal, task, "inspect failing test diagnostics"));

            var artifact = Assert.Single(package.Artifacts, item =>
                item.Identity.Value.StartsWith("goal/review-finding-receipts/", StringComparison.Ordinal));
            var bytes = Recover(root, artifact);
            using var body = JsonDocument.Parse(bytes);
            Assert.Equal(receipt.ReceiptId, body.RootElement.GetProperty("ReceiptId").GetString());
            var arm = Assert.Single(body.RootElement.GetProperty("FailureDetail").EnumerateArray());
            Assert.Equal(0, arm.GetProperty("ArmIndex").GetInt32());
            var failures = arm.GetProperty("Failures").EnumerateArray().ToArray();
            Assert.Equal(2, failures.Length);
            var failure = failures[0];
            Assert.Equal("Tests.Failure", failure.GetProperty("TestIdentity").GetString());
            Assert.Equal(new string('m', 2000), failure.GetProperty("Message").GetString());
            Assert.True(failure.GetProperty("MessageTruncated").GetBoolean());
            Assert.Equal(stackLines.Take(10), failure.GetProperty("StackLines").EnumerateArray().Select(line => line.GetString()));
            Assert.Equal(5, failure.GetProperty("OmittedStackLineCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, failure.GetProperty("DetailUnavailable").ValueKind);
            Assert.Equal("Tests.Missing", failures[1].GetProperty("TestIdentity").GetString());
            Assert.Contains("detail unavailable: Tests.Missing:", failures[1].GetProperty("DetailUnavailable").GetString()!, StringComparison.Ordinal);

            var raw = JsonSerializer.Serialize(receipt);
            Assert.StartsWith(raw[..^1] + ",\"FailureDetail\":", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
            var hash = WorkerContextArtifact.Hash(bytes);
            Assert.Equal(hash, artifact.ContentHash);
            Assert.Equal($"goal/review-finding-receipts/{hash}.json", artifact.Identity.Value);
            var ledgerArtifact = Assert.Single(package.Artifacts, item => item.Identity.Value == "goal/review-finding-history.json");
            using var ledger = JsonDocument.Parse(Recover(root, ledgerArtifact));
            var reference = Assert.Single(ledger.RootElement.GetProperty("receipt_bodies").EnumerateArray());
            Assert.Equal(hash, reference.GetProperty("sha256").GetString());
            var finding = Assert.Single(ledger.RootElement.GetProperty("findings").EnumerateArray());
            Assert.Equal(hash, Assert.Single(finding.GetProperty("receipt_bodies").EnumerateArray()).GetProperty("sha256").GetString());
            var rounds = package.Artifacts.Where(item =>
                item.Identity.Value.StartsWith("goal/review-finding-rounds/", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(rounds);
            Assert.All(rounds, round =>
            {
                using var roundBody = JsonDocument.Parse(Recover(root, round));
                Assert.Equal(hash, Assert.Single(roundBody.RootElement.GetProperty("ReceiptBodies").EnumerateArray())
                    .GetProperty("sha256").GetString());
            });
            Assert.Equal(1, WorkerContextPackageBuilder.CreateReceipt(package).DuplicateFindingEvidenceReceiptCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData("missing", "missing at")]
    [Xunit.InlineData("absent", "no matching entry")]
    [Xunit.InlineData("unparseable", "unparseable at")]
    [Xunit.InlineData("no-paths", "no result paths recorded")]
    [Xunit.InlineData("relative", "path not fully qualified")]
    public void ReviewReceiptPackagesExplicitUnavailableDetails(string scenario, string expectedCause)
    {
        var root = CreateTempDirectory();
        try
        {
            WriteEmptyRegistry(root);
            var path = Path.Combine(root, "failure.trx");
            if (scenario == "absent") WriteFailureTrx(path, "Tests.Other", "other failure", "other frame");
            if (scenario == "unparseable") File.WriteAllText(path, "not XML");
            if (scenario == "missing") Assert.False(File.Exists(path));
            if (scenario is "absent" or "unparseable") Assert.True(File.Exists(path));
            var paths = scenario == "no-paths" ? Array.Empty<string>() : new[] { scenario == "relative" ? "relative.trx" : path };
            var receipt = RedFailureReceipt(paths);
            var (goal, task) = GoalWithFailureReceipts(receipt);

            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal, task, root, root, BriefFor(goal, task, "inspect unavailable test diagnostics"));

            var artifact = Assert.Single(package.Artifacts, item =>
                item.Identity.Value.StartsWith("goal/review-finding-receipts/", StringComparison.Ordinal));
            var bytes = Recover(root, artifact);
            Assert.NotEmpty(bytes);
            using var body = JsonDocument.Parse(bytes);
            Assert.Equal(receipt.ReceiptId, body.RootElement.GetProperty("ReceiptId").GetString());
            var arm = Assert.Single(body.RootElement.GetProperty("FailureDetail").EnumerateArray());
            var failure = Assert.Single(arm.GetProperty("Failures").EnumerateArray());
            Assert.Equal("Tests.Failure", failure.GetProperty("TestIdentity").GetString());
            var detail = failure.GetProperty("DetailUnavailable").GetString()!;
            Assert.Contains("detail unavailable: Tests.Failure:", detail, StringComparison.Ordinal);
            Assert.Contains(expectedCause, detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void ReviewReceiptDetailsSearchPastReaderFailuresAndPreserveArmAssociation()
    {
        var root = CreateTempDirectory();
        try
        {
            var unreadable = Path.Combine(root, "unreadable.trx");
            var absent = Path.Combine(root, "absent.trx");
            var first = Path.Combine(root, "first.trx");
            var second = Path.Combine(root, "second.trx");
            WriteFailureTrx(absent, "Tests.Other", "other message", "other frame");
            WriteFailureTrx(first, "Tests.Failure", "first message", "first frame");
            WriteFailureTrx(second, "Tests.Failure", "", "");
            var receipt = RedFailureReceipt([unreadable, absent, first, second]);
            receipt = receipt with { Arms = [receipt.Arms![0], receipt.Arms[0] with
                { Arm = FindingEvidenceArm.Baseline, TestResultPaths = [second] }] };
            var reads = new List<string>();
            TestResultReadResult Read(string path)
            {
                reads.Add(path);
                if (path == unreadable) throw new IOException("controlled reader failure");
                return new TrxTestResultSource().Read(path);
            }

            using var body = JsonDocument.Parse(ReviewFindingReceiptFailureDetailBuilder.Build(receipt, Read));

            var arms = body.RootElement.GetProperty("FailureDetail").EnumerateArray().ToArray();
            Assert.Equal(2, arms.Length);
            Assert.Equal("Baseline", arms[1].GetProperty("Arm").GetString());
            Assert.Equal("first message", Assert.Single(arms[0].GetProperty("Failures").EnumerateArray()).GetProperty("Message").GetString());
            var partial = Assert.Single(arms[1].GetProperty("Failures").EnumerateArray());
            Assert.Equal("not recorded", partial.GetProperty("Message").GetString());
            Assert.Equal("not recorded", Assert.Single(partial.GetProperty("StackLines").EnumerateArray()).GetString());
            Assert.Equal(JsonValueKind.Null, partial.GetProperty("DetailUnavailable").ValueKind);
            Assert.Equal(new[] { unreadable, absent, first, second }, reads);

            using var unavailable = JsonDocument.Parse(ReviewFindingReceiptFailureDetailBuilder.Build(
                RedFailureReceipt([unreadable]), Read));
            var failure = Assert.Single(Assert.Single(unavailable.RootElement.GetProperty("FailureDetail").EnumerateArray())
                .GetProperty("Failures").EnumerateArray());
            Assert.Contains("reader error at", failure.GetProperty("DetailUnavailable").GetString()!, StringComparison.Ordinal);
            Assert.Contains("System.IO.IOException", failure.GetProperty("DetailUnavailable").GetString()!, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void ReviewReceiptEnrichmentPreservesUnchangedBodiesAndIdentityConflicts()
    {
        var receipt = RedFailureReceipt([]);
        var green = receipt with { Arms = [receipt.Arms![0] with { Disposition = FindingEvidenceArmDisposition.Green }] };
        var noIdentities = receipt with { Arms = [receipt.Arms![0] with { FailingTestIdentities = [] }] };
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(green), ReviewFindingReceiptFailureDetailBuilder.Build(green));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(noIdentities), ReviewFindingReceiptFailureDetailBuilder.Build(noIdentities));
        var (goal, task) = GoalWithFailureReceipts(receipt, receipt with { Summary = "conflicting content" });

        var error = Assert.Throws<WorkerContextPreparationException>(() =>
            ReviewFindingContextProjector.Project(goal, task, receipt.CandidateSha));

        Assert.Equal("evidence-identity-conflict", error.Reason);
    }

    [Xunit.Fact]
    public void ReviewReceiptPackagesOneFailureDetailPerFailingIdentityThroughReader()
    {
        var path = Path.Combine(Path.GetTempPath(), "red-fixture.trx");
        string[] identities = ["Tests.A", "Tests.B", "Tests.C"];
        var receipt = RedFailureReceipt([path], identities);
        var results = identities.Select(id => new Mcg.AgentOrchestrator.Infrastructure.TestResult(
            id, id, null, [], TestResultStatus.Failed, null, $"Message for {id}",
            $"First frame for {id}\nSecond frame", [], null, null, "fixture")).ToArray();
        TestResultReadResult Read(string file) => new(file, TestResultReadStatus.Readable, results, null);

        using var body = JsonDocument.Parse(ReviewFindingReceiptFailureDetailBuilder.Build(receipt, Read));

        var arm = Assert.Single(body.RootElement.GetProperty("FailureDetail").EnumerateArray());
        var failures = arm.GetProperty("Failures").EnumerateArray().ToArray();
        Assert.Equal(3, failures.Length);
        foreach (var id in identities)
        {
            var failure = Assert.Single(failures, item => item.GetProperty("TestIdentity").GetString() == id);
            Assert.Equal($"Message for {id}", failure.GetProperty("Message").GetString());
            Assert.Equal($"First frame for {id}", failure.GetProperty("StackLines")[0].GetString());
            Assert.Equal(JsonValueKind.Null, failure.GetProperty("DetailUnavailable").ValueKind);
        }
    }

    private static FindingEvidenceReceipt RedFailureReceipt(IReadOnlyList<string> paths, IReadOnlyList<string>? identities = null) => new(
        "failure-receipt", "candidate-sha",
        new FindingEvidenceRequest([new FindingEvidenceSelection("tests/Tests.csproj", "Tests.Failure")]),
        true, false, "candidate failed",
        Arms: [new FindingEvidenceArmReceipt(FindingEvidenceArm.Candidate, "candidate-sha",
            FindingEvidenceArmDisposition.Red, true, false, "test failed",
            FailingTestIdentities: identities ?? ["Tests.Failure"], TestResultPaths: paths)]);

    private static (Goal Goal, TaskSpec Task) GoalWithFailureReceipts(params FindingEvidenceReceipt[] receipts)
    {
        var task = new TaskSpec(TaskId.New(), "Inspect failure diagnostics", AgentRole.Developer);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Package failing test diagnostics", [task]);
        for (var index = 0; index < receipts.Length; index++)
        {
            kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
                "review", ".", 0, "review complete", string.Empty,
                DateTimeOffset.Parse("2026-01-01T00:00:00Z").AddMinutes(index),
                MergedReviewFindings: [new ReviewFinding("failure-finding", ReviewFindingState.Open,
                    new ReviewFindingLocation("src/One.cs", "One.Run"), "diagnostic evidence needed")],
                FindingEvidenceReceipts: [receipts[index]]));
        }
        return (goal, task);
    }

    private static void WriteFailureTrx(string path, string identity, string message, string stack) =>
        new XDocument(new XElement("TestRun", new XElement("Results",
            new XElement("UnitTestResult", new XAttribute("testName", identity), new XAttribute("outcome", "Failed"),
                new XElement("Output", new XElement("ErrorInfo", new XElement("Message", message),
                    new XElement("StackTrace", stack))))))).Save(path);

    [Xunit.Fact]
    public async Task ExhaustiveSemanticSourceInventoryRecoversEveryAuthoritativeSourceAndHash()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            Directory.CreateDirectory(contextDirectory);
            var registryArtifacts = WorkerProfileDispatcher.DeliverableRegistryArtifactPaths
                .Select((path, index) => new
                {
                    Path = path,
                    Role = path == LinkedBacklogRecordEvidence.FileName ? AgentRole.Planner : AgentRole.Developer,
                    Marker = $"registry-source-{index:D2}-{path}-✓",
                    Bytes = Encoding.UTF8.GetBytes($"registry-source-{index:D2}-{path}-✓\r\nfinal newline\n")
                })
                .ToArray();
            foreach (var artifact in registryArtifacts)
            {
                var artifactPath = Path.Combine(
                    contextDirectory,
                    artifact.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(artifactPath)!);
                File.WriteAllBytes(artifactPath, artifact.Bytes);
            }
            File.WriteAllText(
                Path.Combine(contextDirectory, "artifact-registry.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    artifacts = registryArtifacts.Select(artifact => new
                    {
                        path = artifact.Path,
                        exists = true,
                        sha256 = WorkerContextArtifact.Hash(artifact.Bytes),
                        roleVisibility = new[] { artifact.Role.ToString() },
                        hashVerified = true
                    }).ToArray()
                }));
            var kernel = new AgentOrchestratorKernel();
            var priorTask = new TaskSpec(TaskId.New(), "Research upstream behavior", AgentRole.Researcher);
            var task = new TaskSpec(
                TaskId.New(),
                "Implement",
                AgentRole.Developer,
                "required-instruction-source-✓");
            var goal = kernel.CreateGoal("Preserve exact semantic sources", [priorTask, task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            const string criterionOne = "acceptance-criterion-source-one";
            const string criterionTwo = "acceptance-criterion-source-two";
            kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
                "behavioral-contract-source-✓",
                [criterionOne, criterionTwo],
                VerificationClass.TestVerifiable,
                [new RefinedSpecDecision("decision-question-source", "decision-choice-source", "decision-rationale-source")],
                [new RefinedSpecOpenQuestion("open-question-id", "open-question-source", "contract", "Open")])
            {
                OperatorOwnedAcceptanceCriteria = ["operator-owned-criterion-source"]
            });
            const string causalEvent = "causal-event-source-✓";
            kernel.ReportTaskProgress(goal.Id, priorTask.Id, WorkTaskStatus.Running, causalEvent);
            kernel.ReportTaskProgress(
                goal.Id,
                priorTask.Id,
                WorkTaskStatus.Running,
                "CRITERIA CORRECTION: supersedes=obsolete-criterion-source; correction=effective-correction-source");
            kernel.RecordAcceptanceFailure(
                goal.Id,
                ["acceptance-failure-source"],
                branchHeadSha: "branch-head-source",
                mainHeadSha: "main-head-source");
            kernel.RecordCriterionRetryFeedback(goal.Id, task.Id, ["criterion-retry-feedback-source"]);
            var evidenceRequest = new FindingEvidenceRequest(
                [new FindingEvidenceSelection("evidence-project-source", "evidence-class-source")]);
            var findings = new[]
            {
                new ReviewFinding(
                    "finding-source-one",
                    ReviewFindingState.Open,
                    new ReviewFindingLocation("src/One.cs", "One.Run"),
                    "finding-description-source-one",
                    EvidenceRequest: evidenceRequest,
                    EvidenceOutcome: new FindingEvidenceOutcome(
                        true,
                        "evidence-outcome-receipt-source",
                        Detail: "evidence-outcome-detail-source",
                        ResultReason: FindingEvidenceOutcomeReason.ValidEvidence)),
                new ReviewFinding(
                    "finding-source-two",
                    ReviewFindingState.Open,
                    new ReviewFindingLocation("src/Two.cs", "Two.Run"),
                    "finding-description-source-two")
            };
            const string priorResult = "prior-task-result-source-✓\r\n";
            kernel.RecordTaskVerification(goal.Id, priorTask.Id, new TaskVerificationRecord(
                "research",
                root,
                0,
                priorResult,
                string.Empty,
                DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
                MergedReviewFindings: findings,
                FindingEvidenceReceipts:
                [
                    new FindingEvidenceReceipt(
                        "evidence-receipt-source",
                        "candidate-sha-source",
                        evidenceRequest,
                        true,
                        true,
                        "evidence-receipt-summary-source")
                ],
                FullStandardOutput: priorResult,
                FullStandardError: string.Empty));
            const string currentVerificationOutput = "current-verification-output-source-✓\n";
            const string currentVerificationError = "current-verification-error-source-漢字\r\n";
            var checkpointParent = new string('a', 40);
            kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(
                "checkpoint-worker-source",
                "checkpoint-command-source",
                root,
                DateTimeOffset.Parse("2026-01-01T00:00:30Z"),
                BaseCommit: checkpointParent));
            var checkpoint = InterruptedWorkCheckpoint.Create(
                "dispatch-attempt-source",
                goal.Id.Value,
                task.Id.Value,
                task.RequiredRole,
                "goal/context-source",
                root,
                checkpointParent,
                ProviderFailureKind.Connectivity,
                DateTimeOffset.Parse("2026-01-01T00:00:45Z"),
                new string('c', 40));
            kernel.RequeueInterruptedDispatch(
                goal.Id,
                task.Id,
                "checkpoint-context-source",
                RetryCause.ProviderInterruption,
                checkpoint.DispatchId,
                checkpoint);
            kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
                "verify-current",
                root,
                1,
                currentVerificationOutput,
                currentVerificationError,
                DateTimeOffset.Parse("2026-01-01T00:01:00Z"),
                FullStandardOutput: currentVerificationOutput,
                FullStandardError: currentVerificationError));
            File.WriteAllText(
                Path.Combine(root, ".orchestrator-handoff.md"),
                string.Join("\r\n",
                    "# Prior Task Handoff",
                    string.Empty,
                    "## Planner: compatibility-source",
                    string.Empty,
                    "### Verification Output",
                    "legacy-handoff-source-✓",
                    string.Empty,
                    "---",
                    string.Empty));
            var brief = BriefFor(
                goal,
                task,
                "required-brief-instruction-source-✓",
                "header-residual-instruction-source-✓");
            var observations = new List<WorkerProfileDispatcher.SemanticSourceObservation>();

            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                brief,
                observedSources: observations);

            var plannerTask = new TaskSpec(TaskId.New(), "Plan semantic sources", AgentRole.Planner);
            var plannerGoal = new AgentOrchestratorKernel().CreateGoal("Planner semantic sources", [plannerTask]);
            var plannerObservations = new List<WorkerProfileDispatcher.SemanticSourceObservation>();
            const string backlogPointer = "linked-backlog-pointer-source-✓";
            var plannerPackage = WorkerProfileDispatcher.BuildContextPackage(
                plannerGoal,
                plannerTask,
                root,
                contextDirectory,
                BriefFor(plannerGoal, plannerTask, "planner-instruction-source"),
                observedSources: plannerObservations,
                linkedBacklogPointer: backlogPointer);
            var rolePackages = new Dictionary<AgentRole, WorkerContextPackage>
            {
                [AgentRole.Developer] = package,
                [AgentRole.Planner] = plannerPackage
            };
            Assert.DoesNotContain(package.Artifacts, artifact =>
                artifact.Identity.Value is "context/linked-backlog-record.md" or "goal/linked-backlog-pointer.md");
            var plannerRecord = Assert.Single(plannerPackage.Artifacts, artifact =>
                artifact.Identity.Value == "context/linked-backlog-record.md");
            Assert.Equal(ContextDeliveryMode.OnDemandFile, plannerRecord.DeliveryMode);
            Assert.Equal([AgentRole.Planner], plannerRecord.RoleVisibility);

            var findingHistory = Assert.Single(package.Artifacts,
                artifact => artifact.Identity.Value == "goal/review-finding-history.json");
            using var findingHistoryDocument = System.Text.Json.JsonDocument.Parse(Recover(root, findingHistory));
            var recoveredReceiptBodies = findingHistoryDocument.RootElement.GetProperty("receipt_bodies")
                .EnumerateArray()
                .Select(reference =>
                {
                    var identity = reference.GetProperty("logical_identity").GetString()!;
                    var artifact = Assert.Single(package.Artifacts, candidate => candidate.Identity.Value == identity);
                    Assert.Equal(ContextDeliveryMode.OnDemandFile, artifact.DeliveryMode);
                    var bytes = Recover(root, artifact);
                    Assert.Equal(reference.GetProperty("sha256").GetString(), WorkerContextArtifact.Hash(bytes));
                    return bytes;
                })
                .ToArray();
            Assert.Contains(recoveredReceiptBodies,
                bytes => Encoding.UTF8.GetString(bytes).Contains("evidence-receipt-summary-source", StringComparison.Ordinal));
            var recoveredRoundBodies = findingHistoryDocument.RootElement.GetProperty("rounds")
                .EnumerateArray()
                .Select(reference => reference.GetProperty("body"))
                .Select(reference =>
                {
                    var identity = reference.GetProperty("logical_identity").GetString()!;
                    var artifact = Assert.Single(package.Artifacts, candidate => candidate.Identity.Value == identity);
                    Assert.Equal(ContextDeliveryMode.OnDemandFile, artifact.DeliveryMode);
                    var bytes = Recover(root, artifact);
                    Assert.Equal(reference.GetProperty("sha256").GetString(), WorkerContextArtifact.Hash(bytes));
                    return bytes;
                })
                .ToArray();
            Assert.Contains(recoveredRoundBodies,
                bytes => Encoding.UTF8.GetString(bytes).Contains("evidence-class-source", StringComparison.Ordinal));
            Assert.Contains(recoveredRoundBodies,
                bytes => Encoding.UTF8.GetString(bytes).Contains("evidence-outcome-detail-source", StringComparison.Ordinal));

            var expectedSources = new List<ExpectedSemanticSource>
            {
                new("goal objective", "goal/objective.md", "Preserve exact semantic sources"),
                new("task description", "task/description.md", "Implement"),
                new("task metadata", "task/metadata.json", task.Id.Value),
                new("behavioral contract", "goal/refined-spec.json", "behavioral-contract-source-✓"),
                new ExpectedSemanticSource("acceptance criterion one", "goal/refined-spec.json", criterionOne),
                new ExpectedSemanticSource("acceptance criterion two", "goal/refined-spec.json", criterionTwo),
                new("decision", "goal/refined-spec.json", "decision-choice-source"),
                new("open question", "goal/refined-spec.json", "open-question-source"),
                new("operator-owned criterion", "goal/refined-spec.json", "operator-owned-criterion-source"),
                new("effective correction", "goal/effective-acceptance-criteria-corrections.json", "effective-correction-source"),
                new("acceptance failure", "goal/latest-acceptance-failure.json", "acceptance-failure-source"),
                new ExpectedSemanticSource("finding one", "goal/review-finding-history.json", "finding-source-one"),
                new ExpectedSemanticSource("finding two", "goal/review-finding-history.json", "finding-source-two"),
                new ExpectedSemanticSource("causal event", "goal/timeline.json", causalEvent),
                new ExpectedSemanticSource("prior-task result", $"prior/{priorTask.Id.Value}/verification-output", priorResult.Trim()),
                new ExpectedSemanticSource("required instruction", "task/verification-plan.md", "required-instruction-source-✓"),
                new("criterion retry feedback", "task/criterion-retry-feedback.json", "criterion-retry-feedback-source"),
                new("current verification output", "task/last-verification/stdout", currentVerificationOutput.Trim()),
                new("current verification error", "task/last-verification/stderr", currentVerificationError),
                new("legacy handoff", "legacy-handoff/v0/1", "legacy-handoff-source-✓"),
                new("header residual", "brief/header-residual.md", "header-residual-instruction-source-✓"),
                new ExpectedSemanticSource("brief instruction", "brief/current.md", "required-brief-instruction-source-✓")
            };
            expectedSources.AddRange(registryArtifacts.Select(artifact => new ExpectedSemanticSource(
                $"registered artifact {artifact.Path}",
                $"context/{artifact.Path}",
                artifact.Marker,
                artifact.Role)));
            expectedSources.Add(new ExpectedSemanticSource("linked backlog pointer",
                LinkedBacklogRecordEvidence.PointerIdentity, backlogPointer, AgentRole.Planner));

            Assert.All(expectedSources, expected =>
            {
                var artifact = Assert.Single(rolePackages[expected.Role].Artifacts.Where(candidate =>
                    candidate.Identity.Value == expected.LogicalIdentity));
                var recovered = Recover(root, artifact);
                Assert.Equal(artifact.ContentHash, WorkerContextArtifact.Hash(recovered));
                AssertRecoveredContainsSemanticValue(recovered, expected.Marker);
            });

            var dispatchRoot = Path.Combine(root, "dispatch-scenario");
            var dispatchContext = Path.Combine(dispatchRoot, ".orchestrator-context", "goal");
            WriteEmptyRegistry(dispatchContext);
            Directory.CreateDirectory(Path.Combine(dispatchRoot, "docs"));
            File.WriteAllText(Path.Combine(dispatchRoot, "docs", "worker-policy.md"), "dispatch-worker-policy-source-✓");
            var dispatchKernel = new AgentOrchestratorKernel();
            var dispatchTask = new TaskSpec(TaskId.New(), "Dispatch source", AgentRole.Developer);
            var dispatchGoal = dispatchKernel.CreateGoal("Dispatch semantic source", [dispatchTask]);
            var developer = AgentCatalog.Default().GetRequired(AgentRole.Developer);
            dispatchKernel.ActivateGoal(dispatchGoal.Id, [developer]);
            dispatchKernel.RecordTaskDispatch(
                dispatchGoal.Id,
                dispatchTask.Id,
                new TaskDispatchRecord(
                    "dispatch-worker-source",
                    "dispatch-command-source",
                    dispatchRoot,
                    DateTimeOffset.Parse("2026-01-01T00:02:00Z"),
                    ProviderName: "OpenAI",
                    ModelName: AgentCatalog.OpenAiSolSubscriptionModelAlias));
            var dispatchObservations = new List<WorkerProfileDispatcher.SemanticSourceObservation>();
            var dispatchPackage = WorkerProfileDispatcher.BuildContextPackage(
                dispatchGoal,
                dispatchTask,
                dispatchRoot,
                dispatchContext,
                BriefFor(dispatchGoal, dispatchTask, "dispatch-instruction-source"),
                observedSources: dispatchObservations,
                workerProfile: WorkerProfileCatalog.Default().GetRequired("codex-cli"));
            var dispatchArtifact = Assert.Single(dispatchPackage.Artifacts,
                candidate => candidate.Identity.Value == "task/last-dispatch.json");
            var dispatchJson = Encoding.UTF8.GetString(Recover(dispatchRoot, dispatchArtifact));
            using var dispatchDocument = System.Text.Json.JsonDocument.Parse(dispatchJson);
            var dispatchRootElement = dispatchDocument.RootElement;
            Assert.Equal("dispatch-worker-source", dispatchRootElement.GetProperty("WorkerName").GetString());
            Assert.Equal("dispatch-command-source", dispatchRootElement.GetProperty("Command").GetString());
            Assert.Equal(dispatchRoot, dispatchRootElement.GetProperty("WorkingDirectory").GetString());
            Assert.Equal(
                DateTimeOffset.Parse("2026-01-01T00:02:00Z"),
                dispatchRootElement.GetProperty("DispatchedAt").GetDateTimeOffset());

            var executionRoot = Path.Combine(root, "execution-scenario");
            var executionContext = Path.Combine(executionRoot, ".orchestrator-context", "goal");
            WriteEmptyRegistry(executionContext);
            var executionKernel = new AgentOrchestratorKernel();
            var executionTask = new TaskSpec(TaskId.New(), "Execution source", AgentRole.Developer);
            var executionGoal = executionKernel.CreateGoal("Execution semantic source", [executionTask]);
            executionKernel.ActivateGoal(executionGoal.Id, [developer]);
            var executionProvider = new FakeSmokeProvider(
                "last-model-output-source-✓",
                providerName: "OpenAI");
            await new AgentTaskRunner(
                executionKernel,
                [developer],
                new InMemoryModelProviderRegistry([executionProvider]))
                .RunAsync(executionGoal.Id, executionTask.Id);
            var executionObservations = new List<WorkerProfileDispatcher.SemanticSourceObservation>();
            var executionPackage = WorkerProfileDispatcher.BuildContextPackage(
                executionGoal,
                executionTask,
                executionRoot,
                executionContext,
                BriefFor(executionGoal, executionTask, "execution-instruction-source"),
                observedSources: executionObservations);
            var executionArtifact = Assert.Single(executionPackage.Artifacts.Where(candidate =>
                candidate.Identity.Value == "task/last-model-output.txt"));
            Assert.Equal(
                "last-model-output-source-✓",
                Encoding.UTF8.GetString(Recover(executionRoot, executionArtifact)));

            var reviewerRoot = Path.Combine(root, "reviewer-scope-scenario");
            var reviewerContext = Path.Combine(reviewerRoot, ".orchestrator-context", "goal");
            WriteEmptyRegistry(reviewerContext);
            var reviewerKernel = new AgentOrchestratorKernel();
            var reviewerTask = new TaskSpec(TaskId.New(), "Reviewer scope source", AgentRole.Reviewer);
            var reviewerGoal = reviewerKernel.CreateGoal("Reviewer scope semantic sources", [reviewerTask]);
            var reviewerPaths = Enumerable.Range(0, WorkerGitContext.ReviewerChangedFilePromptMaxFiles + 1)
                .Select(index => $"src/reviewer-{index:D3}.cs")
                .ToArray();
            var reviewerConflictPaths = Enumerable.Range(0, WorkerGitContext.ReviewerChangedFilePromptMaxFiles + 1)
                .Select(index => $"src/conflict-{index:D3}.cs")
                .ToArray();
            var reviewerObservations = new List<WorkerProfileDispatcher.SemanticSourceObservation>();
            var reviewerPackage = WorkerProfileDispatcher.BuildContextPackage(
                reviewerGoal,
                reviewerTask,
                reviewerRoot,
                reviewerContext,
                BriefFor(reviewerGoal, reviewerTask, "reviewer-scope-instruction-source"),
                observedSources: reviewerObservations,
                reviewerScopeChangedFiles: reviewerPaths,
                reviewerScopeMergeBase: new string('b', 40),
                reviewerScopeTotalChangedFileCount: reviewerPaths.Length,
                reviewerMergeTreeClean: false,
                reviewerMergeTreeConflictPaths: reviewerConflictPaths,
                reviewerMergeTreeTotalConflictPathCount: reviewerConflictPaths.Length,
                deferredEvidence: new DeferredNoChangeEvidenceContext(reviewerGoal.Id.Value, null,
                    [new("source-developer", new string('b', 40), null, null, null, false,
                        DeferredNoChangeEvidenceAvailability.Unavailable, [], [], [], null, null, "inventory-unavailable")]));

            var scenarios = new[]
            {
                new ObservedPackage(root, package, observations),
                new ObservedPackage(root, plannerPackage, plannerObservations),
                new ObservedPackage(dispatchRoot, dispatchPackage, dispatchObservations),
                new ObservedPackage(executionRoot, executionPackage, executionObservations),
                new ObservedPackage(reviewerRoot, reviewerPackage, reviewerObservations)
            };
            var observedSourceKinds = scenarios
                .SelectMany(scenario => scenario.Observations)
                .Select(observation => observation.Source)
                .Distinct()
                .OrderBy(source => source)
                .ToArray();
            Assert.Equal(
                Enum.GetValues<WorkerProfileDispatcher.WorkerContextSemanticSource>(),
                observedSourceKinds);
            Assert.All(scenarios, scenario => Assert.All(scenario.Observations, observation =>
            {
                var artifact = Assert.Single(scenario.Package.Artifacts.Where(candidate =>
                    candidate.Identity.Value == observation.LogicalIdentity));
                var recovered = Recover(scenario.WorkingDirectory, artifact);
                Assert.Equal(artifact.ContentHash, WorkerContextArtifact.Hash(recovered));
            }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void RetractedClarificationIsRemovedStructurallyWithoutMutatingUnrelatedArtifacts()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            Directory.CreateDirectory(contextDirectory);
            var kernel = new AgentOrchestratorKernel();
            var priorTask = new TaskSpec(TaskId.New(), "Research", AgentRole.Researcher);
            var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
            var goal = kernel.CreateGoal("Preserve active clarification only", [priorTask, task]);
            const string activeText = "active-clarification-source-✓";
            const string retractedText = "retracted “clarification” \\ source-must-disappear-漢字";
            const string priorUnrelatedText = "prior-authoritative-content-must-survive-✓";
            const string registryUnrelatedText = "registered-authoritative-content-must-survive-漢字";
            var registryBytes = Encoding.UTF8.GetBytes(
                $"{registryUnrelatedText}\n{retractedText}\nregistered-tail\n");
            File.WriteAllBytes(Path.Combine(contextDirectory, "prior-task-evidence.md"), registryBytes);
            File.WriteAllText(
                Path.Combine(contextDirectory, "artifact-registry.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    artifacts = new[]
                    {
                        new
                        {
                            path = "prior-task-evidence.md",
                            exists = true,
                            sha256 = WorkerContextArtifact.Hash(registryBytes),
                            roleVisibility = new[] { "Developer" },
                            hashVerified = true
                        }
                    }
                }));
            var active = new HumanInputAnswerRecord(
                "active-answer",
                activeText,
                DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
                BriefVersion: 1);
            var retracted = new HumanInputAnswerRecord(
                "retracted-answer",
                retractedText,
                DateTimeOffset.Parse("2026-01-01T00:01:00Z"),
                SupersededByAnswerId: active.Id,
                BriefVersion: 1);
            var baseSpec = new RefinedSpec(
                "contract",
                ["criterion"],
                VerificationClass.TestVerifiable,
                [],
                []);
            kernel.SetGoalRefinedSpec(goal.Id, baseSpec with
            {
                ClarificationAnswerHistory = [retracted, active]
            });
            var priorOutput = $"{priorUnrelatedText}\r\n{retractedText}\r\nprior-tail\r\n";
            kernel.RecordTaskVerification(goal.Id, priorTask.Id, new TaskVerificationRecord(
                "research",
                root,
                0,
                priorOutput,
                string.Empty,
                DateTimeOffset.Parse("2026-01-01T00:02:00Z"),
                FullStandardOutput: priorOutput,
                FullStandardError: string.Empty));

            var withRetractedHistory = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                BriefFor(goal, task, "preserve canonical clarifications"));
            var refinedSpecArtifact = Assert.Single(withRetractedHistory.Artifacts.Where(candidate =>
                candidate.Identity.Value == "goal/refined-spec.json"));
            var recovered = Recover(root, refinedSpecArtifact);
            using var refinedSpecJson = System.Text.Json.JsonDocument.Parse(recovered);
            var clarificationHistory = refinedSpecJson.RootElement.GetProperty("ClarificationAnswerHistory");

            var authoritativeAnswer = Assert.Single(clarificationHistory.EnumerateArray());
            Assert.Equal(activeText, authoritativeAnswer.GetProperty("Text").GetString());
            Assert.DoesNotContain(retractedText, Encoding.UTF8.GetString(recovered), StringComparison.Ordinal);
            Assert.DoesNotContain(
                System.Text.Json.JsonSerializer.Serialize(retractedText)[1..^1],
                Encoding.UTF8.GetString(recovered),
                StringComparison.Ordinal);
            var priorArtifact = Assert.Single(withRetractedHistory.Artifacts.Where(candidate =>
                candidate.Identity.Value == $"prior/{priorTask.Id.Value}/verification-output"));
            var registryArtifact = Assert.Single(withRetractedHistory.Artifacts.Where(candidate =>
                candidate.Identity.Value == "context/prior-task-evidence.md"));
            var projectedPrior = Encoding.UTF8.GetString(Recover(root, priorArtifact));
            var filteredRegistry = HumanInputRetractionPolicy.Apply(
                Encoding.UTF8.GetString(registryBytes),
                [],
                [retracted, active]);
            Assert.Equal(Encoding.UTF8.GetBytes(filteredRegistry), Recover(root, registryArtifact));
            Assert.Contains(priorUnrelatedText, projectedPrior, StringComparison.Ordinal);
            Assert.Contains($"stable_id=prior/{priorTask.Id.Value}/verification-output", projectedPrior, StringComparison.Ordinal);
            Assert.Contains(registryUnrelatedText, filteredRegistry, StringComparison.Ordinal);
            Assert.DoesNotContain(retractedText, projectedPrior, StringComparison.Ordinal);
            Assert.DoesNotContain(retractedText, filteredRegistry, StringComparison.Ordinal);

            kernel.SetGoalRefinedSpec(goal.Id, baseSpec with
            {
                ClarificationAnswerHistory = [active]
            });
            var activeOnly = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                BriefFor(goal, task, "preserve canonical clarifications"));
            var activeOnlyRefinedSpecArtifact = Assert.Single(activeOnly.Artifacts.Where(candidate =>
                candidate.Identity.Value == "goal/refined-spec.json"));

            Assert.Equal(activeOnlyRefinedSpecArtifact.ContentHash, refinedSpecArtifact.ContentHash);
            Assert.Equal(
                WorkerContextPackageBuilder.ComputeSemanticPackageId([activeOnlyRefinedSpecArtifact]),
                WorkerContextPackageBuilder.ComputeSemanticPackageId([refinedSpecArtifact]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, true, "registry-artifact-missing")]
    [Xunit.InlineData(true, false, "registry-artifact-hash-unverified")]
    public void RequiredRegistryArtifactInvalidStateFailsLoudly(
        bool exists,
        bool hashVerified,
        string expectedReason)
    {
        var error = Assert.Throws<WorkerContextPreparationException>(() =>
            WorkerProfileDispatcher.RequireRegistryArtifactReady("research-notes.md", exists, hashVerified));

        Assert.Equal(expectedReason, error.Reason);
    }

    [Xunit.Fact]
    public void UnknownRegistryArtifactDefaultsToCompleteInlineDelivery()
    {
        var root = CreateTempDirectory();
        try
        {
            var contextDirectory = Path.Combine(root, ".orchestrator-context", "goal");
            Directory.CreateDirectory(contextDirectory);
            var bytes = Encoding.UTF8.GetBytes("new artifact kind ✓\n");
            File.WriteAllBytes(Path.Combine(contextDirectory, "future-context.md"), bytes);
            File.WriteAllText(
                Path.Combine(contextDirectory, "artifact-registry.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    artifacts = new[]
                    {
                        new
                        {
                            path = "future-context.md",
                            exists = true,
                            sha256 = WorkerContextArtifact.Hash(bytes),
                            roleVisibility = new[] { "Developer" },
                            hashVerified = true
                        }
                    }
                }));
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
            var goal = kernel.CreateGoal("Deliver future context", [task]);

            var package = WorkerProfileDispatcher.BuildContextPackage(
                goal,
                task,
                root,
                contextDirectory,
                BriefFor(goal, task, "use all context"));

            var artifact = Assert.Single(package.Artifacts.Where(candidate =>
                candidate.Identity.Value == "context/future-context.md"));
            Assert.Equal(ContextDeliveryMode.InlineFull, artifact.DeliveryMode);
            Assert.Equal(bytes, artifact.AuthoritativeBytes);
            Assert.Null(artifact.MandatoryRelativePath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void FinalizedManifestUsesRecoveredMandatoryArtifact()
    {
        var bytes = Encoding.UTF8.GetBytes("complete fallback bytes");
        var source = Artifact(
            "context/research-notes.md",
            bytes,
            ContextDeliveryMode.MandatoryFile,
            "missing/research-notes.md");
        var builder = new WorkerContextPackageBuilder();
        var prepared = builder.Prepare(AgentRole.Developer, CreateTempDirectory(), [source]);
        var effective = Assert.Single(prepared.Artifacts);
        Assert.Equal(ContextDeliveryMode.MandatoryFile, effective.DeliveryMode);
        var inventory = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new { identity = effective.Identity.Value, mode = effective.DeliveryMode.ToString() }
        });
        var manifest = WorkerContextArtifact.Create(
            new LogicalArtifactIdentity("context/manifest.v1.json"),
            ContextArtifactKind.ContextManifest,
            inventory,
            [AgentRole.Developer],
            ContextDeliveryMode.InlineFull,
            ContextContractVersion.V1);

        var finalPackage = builder.AppendFinalizedInlineArtifact(prepared, manifest);

        Assert.Contains(finalPackage.Artifacts, artifact =>
            artifact.Identity == source.Identity && artifact.DeliveryMode == ContextDeliveryMode.MandatoryFile);
        Assert.Contains("\"mode\":\"MandatoryFile\"", Encoding.UTF8.GetString(manifest.AuthoritativeBytes!), StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void HeaderResidualRetainsAllInstructionsWhileRemovingTypedAndOperationalProjections()
    {
        var header = new[]
        {
            "# Agent Task Brief",
            "<!-- ACCUMULATED_RETRY_FEEDBACK_START -->",
            "bounded retry projection",
            "<!-- ACCUMULATED_RETRY_FEEDBACK_END -->",
            "Goal: full goal projection",
            "continued goal projection",
            "Goal id: goal-id",
            "Goal status: Active",
            "Decision context: do not attempt to reach dashboard APIs or orchestrator state.",
            "A newly introduced mandatory instruction must survive by default.",
            "Task: full task projection",
            "continued task projection",
            "Task role: Developer",
            "Task status: Assigned",
            "Task id: task-id",
            "Working directory, use absolute paths: C:\\machine-a\\repo",
            "Context files: read C:\\machine-a\\repo\\context\\digest.md first.",
            "Current target context:",
            "- Branch: goal/test",
            "- HEAD commit: abc123",
        };
        var task = new TaskSpec(TaskId.New(), "Test the header residual.", AgentRole.Developer);
        var goal = new AgentOrchestratorKernel().CreateGoal("Preserve header instructions.", [task]);
        var source = TypedBriefSourceFixture.Create(goal, task, "worker instruction", header);

        var residual = WorkerContextRenderer.CreateHeaderResidual(source);

        Assert.Contains("Decision context: do not attempt", residual, StringComparison.Ordinal);
        Assert.Contains("newly introduced mandatory instruction", residual, StringComparison.Ordinal);
        Assert.Contains("Current target context:", residual, StringComparison.Ordinal);
        Assert.DoesNotContain("bounded retry projection", residual, StringComparison.Ordinal);
        Assert.DoesNotContain("goal projection", residual, StringComparison.Ordinal);
        Assert.DoesNotContain("task projection", residual, StringComparison.Ordinal);
        Assert.DoesNotContain("machine-a", residual, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void HeaderResidualPreservesLiteralProjectionMarkerText()
    {
        const string literalBoundary = "<!-- WORKER_CONTEXT_TYPED_PROJECTION_START:context/research-notes.md -->";
        var header = new[]
        {
            "# Agent Task Brief",
            $"Goal: full goal projection {literalBoundary}",
            "Goal id: goal-id",
            "Goal status: Active",
            $"Operator instruction preserves {literalBoundary}",
            $"Task: full task projection {literalBoundary}",
            "Task role: Developer",
            "Task status: Assigned",
            "Task id: task-id",
        };
        var task = new TaskSpec(TaskId.New(), "Test the header residual.", AgentRole.Developer);
        var goal = new AgentOrchestratorKernel().CreateGoal("Preserve header instructions.", [task]);
        var source = TypedBriefSourceFixture.Create(goal, task, "worker instruction", header);

        var residual = WorkerContextRenderer.CreateHeaderResidual(source);

        Assert.DoesNotContain("WORKER_CONTEXT_TYPED_PROJECTION_LITERAL:", residual, StringComparison.Ordinal);
        Assert.DoesNotContain("goal projection", residual, StringComparison.Ordinal);
        Assert.DoesNotContain("task projection", residual, StringComparison.Ordinal);
        Assert.Contains($"Operator instruction preserves {literalBoundary}", residual, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void TypedBriefRetractsBoundaryShapedStaleAnswer()
    {
        const string literalBoundary = "<!-- WORKER_CONTEXT_TYPED_PROJECTION_START:context/collision.md -->";
        var staleAnswer = $"stale-choice {literalBoundary}";
        var task = new TaskSpec(TaskId.New(), "Implement the corrected choice.", AgentRole.Developer);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal($"Earlier choice: {staleAnswer}", [task]);
        var request = kernel.RequestHumanInput(goal.Id, task.Id, "Which choice should govern?");
        kernel.SubmitHumanInput(request.Id, staleAnswer);
        kernel.SupersedeHumanInput(
            goal.Id,
            request.Id,
            "corrected-choice",
            HumanInputAnswerOrigin.Operator);

        var brief = kernel.BuildTaskBriefSource(goal.Id, task.Id).ProjectLegacyMarkedTextV1().Content;

        Assert.Contains("corrected-choice", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("stale-choice", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("WORKER_CONTEXT_TYPED_PROJECTION_LITERAL:", brief, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void SerializeSemanticTimeline_CanonicalAuthoritativeBytesBindIdentityWithoutRootsOrTimestamps()
    {
        var rootA = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "machine-a", "repo"));
        var rootB = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "machine-b", "repo"));
        var goalId = GoalId.New();
        var occurredAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var recordedAt = DateTimeOffset.Parse("2026-01-01T00:01:00Z");
        var satisfiedAt = DateTimeOffset.Parse("2026-01-01T00:02:00Z");
        var first = new ProgressEvent(
            goalId,
            null,
            ProgressKind.TaskNote,
            $"Read {rootA}\\evidence.md",
            occurredAt,
            OperatorGates:
            [
                new OperatorGateRecord(
                    "deliverable",
                    "source",
                    recordedAt,
                    satisfiedAt,
                    $"Verified {rootA}\\receipt.md")
            ]);
        var second = first with
        {
            Message = $"Read {rootB}\\evidence.md",
            OccurredAt = occurredAt.AddDays(1),
            OperatorGates =
            [
                (first.OperatorGates!.Single() with
                {
                    RecordedAt = recordedAt.AddDays(1),
                    SatisfiedAt = satisfiedAt.AddDays(1),
                    SatisfactionEvidence = $"Verified {rootB}\\receipt.md"
                })
            ]
        };
        var meaningfullyChanged = second with { Message = "Read different evidence" };
        var laterEvent = second with { Kind = ProgressKind.TaskFailed, Message = "Causal successor" };

        var bytesA = WorkerProfileDispatcher.SerializeSemanticTimeline(
            [first], rootA, Path.Combine(rootA, ".orchestrator-context", goalId.Value));
        var bytesWithTimestampAndRootChanges = WorkerProfileDispatcher.SerializeSemanticTimeline(
            [second], rootB, Path.Combine(rootB, ".orchestrator-context", goalId.Value));
        var meaningfulBytes = WorkerProfileDispatcher.SerializeSemanticTimeline(
            [meaningfullyChanged], rootB, Path.Combine(rootB, ".orchestrator-context", goalId.Value));
        var bytesInCausalOrder = WorkerProfileDispatcher.SerializeSemanticTimeline(
            [second, laterEvent], rootB, Path.Combine(rootB, ".orchestrator-context", goalId.Value));
        var bytesInReverseOrder = WorkerProfileDispatcher.SerializeSemanticTimeline(
            [laterEvent, second], rootB, Path.Combine(rootB, ".orchestrator-context", goalId.Value));
        var builder = new WorkerContextPackageBuilder();
        var packageA = builder.Prepare(
            AgentRole.Developer,
            rootA,
            [Artifact(
                "timeline/causal-events.json",
                bytesA,
                ContextDeliveryMode.InlineFull)]);
        var packageWithTimestampAndRootChanges = builder.Prepare(
            AgentRole.Developer,
            rootB,
            [Artifact(
                "timeline/causal-events.json",
                bytesWithTimestampAndRootChanges,
                ContextDeliveryMode.InlineFull)]);
        var packageWithMeaningfulChange = builder.Prepare(
            AgentRole.Developer,
            rootB,
            [Artifact(
                "timeline/causal-events.json",
                meaningfulBytes,
                ContextDeliveryMode.InlineFull)]);
        var packageInCausalOrder = builder.Prepare(
            AgentRole.Developer,
            rootB,
            [Artifact(
                "timeline/causal-events.json",
                bytesInCausalOrder,
                ContextDeliveryMode.InlineFull)]);
        var packageInReverseOrder = builder.Prepare(
            AgentRole.Developer,
            rootB,
            [Artifact(
                "timeline/causal-events.json",
                bytesInReverseOrder,
                ContextDeliveryMode.InlineFull)]);

        Assert.Equal(bytesA, bytesWithTimestampAndRootChanges);
        Assert.Equal(WorkerContextArtifact.Hash(bytesA), Assert.Single(packageA.Artifacts).ContentHash);
        Assert.Equal(WorkerContextArtifact.Hash(bytesWithTimestampAndRootChanges), Assert.Single(packageWithTimestampAndRootChanges.Artifacts).ContentHash);
        Assert.Equal(packageA.SemanticPackageId, packageWithTimestampAndRootChanges.SemanticPackageId);
        Assert.NotEqual(packageA.SemanticPackageId, packageWithMeaningfulChange.SemanticPackageId);
        Assert.NotEqual(packageInCausalOrder.SemanticPackageId, packageInReverseOrder.SemanticPackageId);
        using var document = System.Text.Json.JsonDocument.Parse(bytesA);
        var serializedEvent = document.RootElement[0];
        var serializedGate = serializedEvent.GetProperty("OperatorGates")[0];
        Assert.Equal("Read ${workspace-root}/evidence.md", serializedEvent.GetProperty("Message").GetString());
        Assert.Equal("Verified ${workspace-root}/receipt.md", serializedGate.GetProperty("SatisfactionEvidence").GetString());
        Assert.False(serializedEvent.TryGetProperty("OccurredAt", out _));
        Assert.False(serializedGate.TryGetProperty("RecordedAt", out _));
        Assert.False(serializedGate.TryGetProperty("SatisfiedAt", out _));
        var json = Encoding.UTF8.GetString(bytesA);
        Assert.DoesNotContain(rootA.Replace("\\", "/", StringComparison.Ordinal), json, StringComparison.OrdinalIgnoreCase);
    }

    [Xunit.Fact]
    public void SerializeSemanticTimeline_OmitsOperationalGateTimestamps()
    {
        var root = Path.GetTempPath();
        var goalId = GoalId.New();
        var gate = new OperatorGateRecord(
            "deliverable",
            "source",
            DateTimeOffset.Parse("2026-01-01T00:01:00Z"));
        var progressEvent = new ProgressEvent(
            goalId,
            null,
            ProgressKind.TaskNote,
            "awaiting operator gate",
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            OperatorGates: [gate]);

        var bytes = WorkerProfileDispatcher.SerializeSemanticTimeline([progressEvent], root, root);

        using var document = System.Text.Json.JsonDocument.Parse(bytes);
        var serializedGate = document.RootElement[0].GetProperty("OperatorGates")[0];
        Assert.False(serializedGate.TryGetProperty("RecordedAt", out _));
        Assert.False(serializedGate.TryGetProperty("SatisfiedAt", out _));
    }

    [Xunit.Fact]
    public void FinalizedManifestBindsAuthoritativeTimelineHashIntoSemanticIdentity()
    {
        var builder = new WorkerContextPackageBuilder();
        var timelineA = Artifact(
            "goal/timeline.json",
            Encoding.UTF8.GetBytes("authoritative timeline at root A and time A"),
            ContextDeliveryMode.InlineFull);
        var timelineB = Artifact(
            "goal/timeline.json",
            Encoding.UTF8.GetBytes("authoritative timeline at root B and time B"),
            ContextDeliveryMode.InlineFull);
        var packageA = WorkerProfileDispatcher.FinalizeContextPackageWithManifest(
            builder,
            builder.Prepare(AgentRole.Developer, Path.GetTempPath(), [timelineA]));
        var packageB = WorkerProfileDispatcher.FinalizeContextPackageWithManifest(
            builder,
            builder.Prepare(AgentRole.Developer, Path.GetTempPath(), [timelineB]));
        var manifestA = Assert.Single(packageA.Artifacts.Where(artifact => artifact.Identity.Value == "context/manifest.v1.json"));
        var manifestB = Assert.Single(packageB.Artifacts.Where(artifact => artifact.Identity.Value == "context/manifest.v1.json"));

        Assert.NotEqual(timelineA.ContentHash, timelineB.ContentHash);
        Assert.NotEqual(manifestA.ContentHash, manifestB.ContentHash);
        Assert.NotEqual(packageA.SemanticPackageId, packageB.SemanticPackageId);
        Assert.Contains(timelineA.ContentHash, Encoding.UTF8.GetString(manifestA.AuthoritativeBytes!), StringComparison.Ordinal);
        Assert.Contains(timelineB.ContentHash, Encoding.UTF8.GetString(manifestB.AuthoritativeBytes!), StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void DeveloperManifestOmitsHeaderRenderedTuplesAndNamesFullInventoryPath()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, true);
        var sharedBytes = Encoding.UTF8.GetBytes("Shared planner instructions.");
        File.WriteAllBytes(Path.Combine(fixture.Root, "planner-plan.md"), sharedBytes);
        File.WriteAllBytes(Path.Combine(fixture.Root, "artifact-registry.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            artifacts = new[] { new { Path = "planner-plan.md", Exists = true, Sha256 = WorkerContextArtifact.Hash(sharedBytes),
                RoleVisibility = new[] { "Developer", "Tester", "Reviewer" }, HashVerified = true } }
        }));
        var package = WorkerProfileDispatcher.BuildContextPackage(fixture.Goal, fixture.Task, fixture.Root, fixture.Root, fixture.Source);
        var prompt = WorkerContextPackageBuilder.Render(package);
        var manifest = PackageManifest(package);
        var manifestText = Encoding.UTF8.GetString(manifest.AuthoritativeBytes!);
        using var document = JsonDocument.Parse(manifestText);
        var compact = document.RootElement;
        Assert.Equal(new[] { "CompatibilityAliases", "FullInventoryPath", "RoleVisibility" },
            compact.EnumerateObject().Select(property => property.Name));
        Assert.Equal(new[] { "artifact-registry.json", "context-package.json", "manifest.md" },
            compact.GetProperty("CompatibilityAliases").EnumerateArray().Select(alias => alias.GetString()));
        var visibility = compact.GetProperty("RoleVisibility");
        Assert.Equal("Developer", visibility.GetProperty("Default").GetString());
        var exception = Assert.Single(visibility.GetProperty("Exceptions").EnumerateArray());
        Assert.Equal(new[] { "LogicalIdentity", "RoleVisibility" }, exception.EnumerateObject().Select(property => property.Name));
        Assert.Equal("context/planner-plan.md", exception.GetProperty("LogicalIdentity").GetString());
        var sharedArtifact = Assert.Single(package.Artifacts, artifact => artifact.Identity.Value == "context/planner-plan.md");
        Assert.Equal(sharedArtifact.RoleVisibility.Select(role => role.ToString()),
            exception.GetProperty("RoleVisibility").EnumerateArray().Select(role => role.GetString()));

        foreach (var artifact in package.Artifacts.Where(artifact =>
            artifact != manifest && artifact.DeliveryMode is ContextDeliveryMode.InlineFull or ContextDeliveryMode.MandatoryFile))
        {
            Assert.DoesNotContain(artifact.ContentHash, manifestText, StringComparison.Ordinal);
            if (artifact != sharedArtifact)
                Assert.DoesNotContain(artifact.Identity.Value, manifestText, StringComparison.Ordinal);
            Assert.Contains(WorkerContextPackageBuilder.RenderArtifact(artifact), prompt, StringComparison.Ordinal);
        }
        var path = compact.GetProperty("FullInventoryPath").GetString()!;
        var expectedInventory = LegacyInventoryBytes(package);
        Assert.Equal($".orchestrator-context/context-manifest/{WorkerContextArtifact.Hash(expectedInventory)}.json", path);
        Assert.Equal(expectedInventory, File.ReadAllBytes(Path.Combine(fixture.Root, path)));
        Assert.Equal(2, prompt.Split(path, StringSplitOptions.None).Length);
    }

    internal static byte[] LegacyInventoryBytes(WorkerContextPackage package) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            ContractVersion = 1,
            CompatibilityAliases = new[] { "artifact-registry.json", "context-package.json", "manifest.md" },
            Artifacts = package.Artifacts.Where(artifact => artifact.Identity.Value != "context/manifest.v1.json" &&
                artifact.DeliveryMode is ContextDeliveryMode.InlineFull or ContextDeliveryMode.MandatoryFile).Select(artifact => new
            {
                LogicalIdentity = artifact.Identity.Value,
                Sha256 = artifact.ContentHash,
                RoleVisibility = artifact.RoleVisibility.Select(role => role.ToString()).ToArray(),
                DeliveryMode = artifact.DeliveryMode.ToString(),
                ContractVersion = artifact.ContractVersion.Value
            }).ToArray()
        });

    private static WorkerContextArtifact PackageManifest(WorkerContextPackage package) =>
        Assert.Single(package.Artifacts, artifact => artifact.Identity.Value == "context/manifest.v1.json");

    [Xunit.Fact]
    public void ReceiptUsesTypedUnknownUsageAndPreservesSectionTruth()
    {
        var artifact = Artifact("criteria/1.md", Encoding.UTF8.GetBytes("criterion ✓"), ContextDeliveryMode.InlineFull);
        var package = new WorkerContextPackageBuilder().Prepare(AgentRole.Tester, Path.GetTempPath(), [artifact]);

        var receipt = WorkerContextPackageBuilder.CreateReceipt(package);

        var section = Assert.Single(receipt.Sections);
        Assert.Equal(artifact.ContentHash, section.ContentHash);
        Assert.Equal(ContextDeliveryMode.InlineFull, section.DeliveryMode);
        Assert.True(section.CharacterCount > 0);
        Assert.Equal(WorkerContextPackageBuilder.RenderArtifact(artifact).Length, section.CharacterCount);
        Assert.Equal(ProviderUsageState.Unknown, receipt.InputTokens.State);
        Assert.Null(receipt.InputTokens.Value);
        Assert.Equal("not-yet-reported", receipt.CachedInputTokens.UnknownReason);
    }

    [Xunit.Fact]
    public void RehydrateAndAppendInlineArtifactPreservesCompletePackageAndRebindsIdentity()
    {
        var root = CreateTempDirectory();
        try
        {
            var builder = new WorkerContextPackageBuilder();
            var originalBytes = Encoding.UTF8.GetBytes("original context ✓\n");
            var original = WorkerProfileDispatcher.FinalizeContextPackageWithManifest(
                builder,
                builder.Prepare(
                    AgentRole.Developer,
                    root,
                    [Artifact("brief/original.md", originalBytes, ContextDeliveryMode.InlineFull)]));
            var rendered = WorkerContextPackageBuilder.Render(original);
            var receipt = WorkerContextPackageBuilder.CreateReceipt(original);
            var guidance = Encoding.UTF8.GetBytes("fresh steering guidance\n");

            var rehydrated = builder.RehydrateAndAppendInlineArtifact(
                AgentRole.Developer,
                root,
                rendered,
                receipt,
                new LogicalArtifactIdentity("steering/progressive-review-guidance.md"),
                guidance);

            Assert.NotEqual(original.SemanticPackageId, rehydrated.SemanticPackageId);
            Assert.Equal(originalBytes, Assert.Single(rehydrated.Artifacts.Where(artifact =>
                artifact.Identity.Value == "brief/original.md")).AuthoritativeBytes);
            Assert.Equal(guidance, Assert.Single(rehydrated.Artifacts.Where(artifact =>
                artifact.Identity.Value == "steering/progressive-review-guidance.md")).AuthoritativeBytes);
            Assert.Single(rehydrated.Artifacts.Where(artifact =>
                artifact.Identity.Value == "context/manifest.v1.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void RehydratedDeveloperPackageRegeneratesIdenticalCompactManifest()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, true);
        var original = fixture.Package;
        var rendered = WorkerContextPackageBuilder.Render(original);
        var receipt = WorkerContextPackageBuilder.CreateReceipt(original);
        var builder = new WorkerContextPackageBuilder();
        var brief = Assert.Single(original.Artifacts, artifact => artifact.Identity.Value == "brief/current.md");
        var originalManifest = PackageManifest(original);
        using var compactManifest = JsonDocument.Parse(originalManifest.AuthoritativeBytes!);
        var path = compactManifest.RootElement.GetProperty("FullInventoryPath").GetString()!;

        var rehydrated = builder.RehydrateAndAppendInlineArtifact(AgentRole.Developer, fixture.Root, rendered, receipt,
            brief.Identity, brief.AuthoritativeBytes!);

        Assert.Equal(originalManifest.AuthoritativeBytes, PackageManifest(rehydrated).AuthoritativeBytes);
        Assert.Equal(original.SemanticPackageId, rehydrated.SemanticPackageId);
        Assert.Equal(LegacyInventoryBytes(original), File.ReadAllBytes(Path.Combine(fixture.Root, path)));

        var added = WorkerContextArtifact.Create(new LogicalArtifactIdentity("steering/fixture.md"),
            ContextArtifactKind.OperatorInstructions, Encoding.UTF8.GetBytes("Follow the retained steering instructions."),
            [AgentRole.Developer], ContextDeliveryMode.InlineFull, ContextContractVersion.V1);
        var updated = builder.RehydrateAndAppendInlineArtifact(AgentRole.Developer, fixture.Root, rendered, receipt,
            added.Identity, added.AuthoritativeBytes!);
        var prepared = builder.Prepare(AgentRole.Developer, fixture.Root,
            original.Artifacts.Where(artifact => artifact != originalManifest).Append(added));
        var expected = WorkerProfileDispatcher.FinalizeContextPackageWithManifest(builder, prepared, contextRoot: fixture.Root);
        Assert.NotEqual(originalManifest.AuthoritativeBytes, PackageManifest(updated).AuthoritativeBytes);
        Assert.Equal(PackageManifest(expected).AuthoritativeBytes, PackageManifest(updated).AuthoritativeBytes);
        Assert.Equal(expected.SemanticPackageId, updated.SemanticPackageId);
    }

    [Xunit.Fact]
    public void AuthoritativeBytes_ReturnedArrayCannotMutateArtifact()
    {
        var original = Encoding.UTF8.GetBytes("immutable\n");
        var artifact = Artifact("instructions/immutable.md", original, ContextDeliveryMode.InlineFull);
        var exposed = artifact.AuthoritativeBytes!;

        exposed[0] = (byte)'X';

        Assert.Equal(original, artifact.AuthoritativeBytes);
        Assert.Equal(WorkerContextArtifact.Hash(original), artifact.ContentHash);
    }

    [Xunit.Fact]
    public void DispatchHostRejectsVisibilityMismatchBeforeWorkerStart()
    {
        var root = CreateTempDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("visible only to planner");
            File.WriteAllBytes(Path.Combine(root, "context.md"), bytes);
            var parameters = new DispatchProcessHost.DispatchRunParameters(
                "worker", root, Path.Combine(root, "out.log"), Path.Combine(root, "err.log"),
                Path.Combine(root, "exit.txt"), null, false, false,
                MandatoryContextFiles:
                [
                    new MandatoryContextFileDescriptor(
                        "context/required.md", "context.md", WorkerContextArtifact.Hash(bytes), 1,
                        AgentRole.Developer, [AgentRole.Planner])
                ]);

            var exception = Record.Exception(() =>
            {
                using var lease = DispatchProcessHost.AcquireMandatoryContextFileLeases(parameters);
            });
            var error = Assert.IsType<InvalidOperationException>(exception);

            Assert.Contains("not visible", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void MandatoryReadAuthorityProbeIsInjectedIntoWorkerCommandBeforeProviderLaunch()
    {
        var root = CreateTempDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("authority-bound bytes");
            File.WriteAllBytes(Path.Combine(root, "context.md"), bytes);
            var startInfo = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
            startInfo.ArgumentList.Add("Write-Output 'provider-launch-marker'");
            var parameters = HostParameters(root, new MandatoryContextFileDescriptor(
                "context/required.md",
                "context.md",
                WorkerContextArtifact.Hash(bytes),
                1,
                AgentRole.Developer,
                [AgentRole.Developer]));

            DispatchProcessHost.PrependMandatoryContextAuthorityPreflight(startInfo, parameters);

            var command = Assert.Single(startInfo.ArgumentList);
            var probe = command.IndexOf("$mcgContextManifestPath", StringComparison.Ordinal);
            var provider = command.IndexOf("provider-launch-marker", StringComparison.Ordinal);
            Assert.True(probe >= 0, command);
            Assert.True(provider > probe, command);
            Assert.Contains("exit 86", command, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void LegacyV1PointerResolvesCompleteHashBoundEvidenceAndRejectsCorruption()
    {
        var bytes = Encoding.UTF8.GetBytes("complete prior evidence\n");
        var identity = new LogicalArtifactIdentity("prior/task-1/evidence.md");
        var representation = LegacyHandoffCompatibilityResolver.CreateV1Pointer(identity, bytes);
        var resolver = new LegacyHandoffCompatibilityResolver(key => key == identity.Value ? bytes : null);

        Assert.Equal(bytes, resolver.Resolve(representation));

        var corrupt = new LegacyHandoffCompatibilityResolver(_ => Encoding.UTF8.GetBytes("corrupt"));
        Assert.Throws<WorkerContextPreparationException>(() => corrupt.Resolve(representation));
    }

    [Xunit.Fact]
    public void DispatchHostRejectsHashMismatchedMandatoryContextBeforeWorkerStart()
    {
        var root = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "context.md"), "actual");
            var parameters = new DispatchProcessHost.DispatchRunParameters(
                "worker",
                root,
                Path.Combine(root, "out.log"),
                Path.Combine(root, "err.log"),
                Path.Combine(root, "exit.txt"),
                null,
                false,
                false,
                MandatoryContextFiles:
                [
                    new MandatoryContextFileDescriptor(
                        "context/required.md",
                        "context.md",
                        WorkerContextArtifact.Hash(Encoding.UTF8.GetBytes("expected")),
                        1,
                        AgentRole.Developer,
                        [AgentRole.Developer])
                ]);

            var exception = Record.Exception(() =>
            {
                using var lease = DispatchProcessHost.AcquireMandatoryContextFileLeases(parameters);
            });
            var error = Assert.IsType<InvalidOperationException>(exception);

            Assert.Contains("hash mismatch", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void DispatchHostRejectsUnsupportedVersionBeforeWorkerStart()
    {
        var root = CreateTempDirectory();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("versioned");
            File.WriteAllBytes(Path.Combine(root, "context.md"), bytes);
            var parameters = HostParameters(root, new MandatoryContextFileDescriptor(
                "context/required.md", "context.md", WorkerContextArtifact.Hash(bytes), 2,
                AgentRole.Developer, [AgentRole.Developer]));

            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                using var lease = DispatchProcessHost.AcquireMandatoryContextFileLeases(parameters);
            });

            Assert.Contains("unsupported contract version", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void DispatchHostRejectsInvalidPathBeforeWorkerStart()
    {
        var root = CreateTempDirectory();
        try
        {
            var parameters = HostParameters(root, new MandatoryContextFileDescriptor(
                "context/required.md", "../outside.md", new string('0', 64), 1,
                AgentRole.Developer, [AgentRole.Developer]));

            Assert.Throws<ArgumentException>(() =>
            {
                using var lease = DispatchProcessHost.AcquireMandatoryContextFileLeases(parameters);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void DispatchHostRejectsReparseTraversalBeforeWorkerStart()
    {
        var root = CreateTempDirectory();
        var outside = CreateTempDirectory();
        var junctionPath = Path.Combine(root, "linked");
        try
        {
            CreateDirectoryJunction(junctionPath, outside);
            var bytes = Encoding.UTF8.GetBytes("outside bytes");
            File.WriteAllBytes(Path.Combine(outside, "context.md"), bytes);
            var parameters = HostParameters(root, new MandatoryContextFileDescriptor(
                "context/required.md", "linked/context.md", WorkerContextArtifact.Hash(bytes), 1,
                AgentRole.Developer, [AgentRole.Developer]));

            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                using var lease = DispatchProcessHost.AcquireMandatoryContextFileLeases(parameters);
            });

            Assert.Contains("reparse point", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(junctionPath))
            {
                Directory.Delete(junctionPath);
            }

            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Xunit.Fact]
    public void DispatchHostRejectsUnreadableMandatoryFileBeforeWorkerStart()
    {
        var root = CreateTempDirectory();
        try
        {
            var path = Path.Combine(root, "context.md");
            var bytes = Encoding.UTF8.GetBytes("locked bytes");
            File.WriteAllBytes(path, bytes);
            using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var parameters = HostParameters(root, new MandatoryContextFileDescriptor(
                "context/required.md", "context.md", WorkerContextArtifact.Hash(bytes), 1,
                AgentRole.Developer, [AgentRole.Developer]));

            Assert.Throws<IOException>(() =>
            {
                using var lease = DispatchProcessHost.AcquireMandatoryContextFileLeases(parameters);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void DispatchHostIntegratedRunDoesNotSpawnWorkerForInvalidMandatoryContext()
    {
        var root = CreateTempDirectory();
        try
        {
            var marker = Path.Combine(root, "worker-started.txt");
            var parameters = HostParameters(root, new MandatoryContextFileDescriptor(
                "context/required.md", "missing.md", new string('0', 64), 1,
                AgentRole.Developer, [AgentRole.Developer])) with
            {
                Command = $"Set-Content -LiteralPath '{marker.Replace("'", "''", StringComparison.Ordinal)}' started"
            };
            var parametersPath = Path.Combine(root, "dispatch.json");
            DispatchProcessHost.WriteParameters(parametersPath, parameters);

            var exitCode = DispatchProcessHost.Run(parametersPath);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static DispatchProcessHost.DispatchRunParameters HostParameters(
        string root,
        MandatoryContextFileDescriptor descriptor) => new(
            "Write-Output worker",
            root,
            Path.Combine(root, "out.log"),
            Path.Combine(root, "err.log"),
            Path.Combine(root, "exit.txt"),
            null,
            false,
            false,
            MandatoryContextFiles: [descriptor]);

    private static WorkerContextArtifact Artifact(
        string identity,
        byte[] bytes,
        ContextDeliveryMode mode,
        string? path = null) => WorkerContextArtifact.Create(
            new LogicalArtifactIdentity(identity),
            mode == ContextDeliveryMode.MandatoryFile ? ContextArtifactKind.RegisteredContext : ContextArtifactKind.OperatorInstructions,
            bytes,
            AllRoles,
            mode,
            ContextContractVersion.V1,
            path);

    private static byte[] Recover(string workingDirectory, WorkerContextArtifact artifact) =>
        artifact.DeliveryMode == ContextDeliveryMode.InlineFull
            ? artifact.AuthoritativeBytes!
            : File.ReadAllBytes(Path.Combine(
                workingDirectory,
                artifact.MandatoryRelativePath!.Replace('/', Path.DirectorySeparatorChar)));

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "/d", "/c", "mklink", "/J", junctionPath, targetPath }
        }) ?? throw new InvalidOperationException("Could not start the directory-junction fixture process.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(outputTask, errorTask);
        var output = outputTask.Result;
        var error = errorTask.Result;
        Assert.True(
            process.ExitCode == 0,
            $"Directory-junction fixture failed with exit {process.ExitCode}. stdout: {output} stderr: {error}");
        Assert.True((File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) != 0);
    }

    private static TaskBriefSource BriefFor(
        Goal goal,
        TaskSpec task,
        string instruction,
        string? headerResidual = null) =>
        TypedBriefSourceFixture.Create(goal, task, instruction, headerResidual is null ? [] : [headerResidual]);

    private sealed record ExpectedSemanticSource(
        string Name, string LogicalIdentity, string Marker, AgentRole Role = AgentRole.Developer);
    private sealed record ObservedPackage(
        string WorkingDirectory,
        WorkerContextPackage Package,
        IReadOnlyList<WorkerProfileDispatcher.SemanticSourceObservation> Observations);

    private static int Count(string value, string needle) =>
        (value.Length - value.Replace(needle, string.Empty, StringComparison.Ordinal).Length) / needle.Length;

    private static string WriteCoverageTrx(string identity)
    {
        var path = Path.Combine(Path.GetTempPath(), $"coverage-{Guid.NewGuid():N}.trx");
        var escaped = System.Security.SecurityElement.Escape(identity);
        File.WriteAllText(
            path,
            $"<TestRun><TestDefinitions><UnitTest id=\"1\" name=\"{escaped}\"><TestMethod className=\"WorkerContextPackageTests\" name=\"InlineFullRecoversExactUtf8Bytes\" /></UnitTest></TestDefinitions><Results><UnitTestResult testId=\"1\" testName=\"{escaped}\" outcome=\"Passed\" /></Results></TestRun>");
        return path;
    }

    private static void AssertRecoveredContainsSemanticValue(byte[] recovered, string expected)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(recovered);
            Assert.Contains(expected, EnumerateJsonStringValues(document.RootElement));
        }
        catch (System.Text.Json.JsonException)
        {
            Assert.Contains(expected, Encoding.UTF8.GetString(recovered), StringComparison.Ordinal);
        }
    }

    private static IEnumerable<string> EnumerateJsonStringValues(System.Text.Json.JsonElement element)
    {
        if (element.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            yield return element.GetString()!;
            yield break;
        }

        if (element.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var value in EnumerateJsonStringValues(item))
                {
                    yield return value;
                }
            }
        }
        else if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                foreach (var value in EnumerateJsonStringValues(property.Value))
                {
                    yield return value;
                }
            }
        }
    }

    private static void WriteEmptyRegistry(string contextDirectory)
    {
        Directory.CreateDirectory(contextDirectory);
        File.WriteAllText(
            Path.Combine(contextDirectory, "artifact-registry.json"),
            System.Text.Json.JsonSerializer.Serialize(new { artifacts = Array.Empty<object>() }));
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mcg-context-package-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}

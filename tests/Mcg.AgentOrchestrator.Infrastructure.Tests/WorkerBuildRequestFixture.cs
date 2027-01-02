using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Win32.SafeHandles;

// Parallel-safe: isolated repository, canonical stores, slot grid, pipe and native child handles.
internal sealed class WorkerBuildRequestFixture : IDisposable
{
    internal enum CompilerMode { Real, Fake, FakeUntilStopped }

    internal readonly string Root = Path.Combine(Path.GetTempPath(), "mcg-worker-build-request-" + Guid.NewGuid().ToString("N"));
    internal readonly string RepositoryRoot;
    internal readonly string StatePath;
    internal readonly AgentOrchestratorKernel Kernel = new();
    internal readonly GoalId GoalId;
    internal readonly TaskId TaskId;
    internal readonly WorkerBuildHostReference Reference;
    internal readonly WorkerBuildInvocationOperations Operations;
    internal readonly WorkerTargetHome? TargetHome;
    internal readonly DotnetBuildStorageRoot Storage;
    internal readonly FixtureTime Time = new();
    internal readonly List<WorkerBuildInvocation> Observed = [];
    internal readonly List<WorkerBuildResponse> Responses = [];
    internal readonly CancellationTokenSource Lifetime = new();
    private readonly bool _lowIntegrity;
    private readonly bool _compilerFailure;
    private readonly CompilerMode _compilerMode;
    private readonly IReadOnlyList<string> _fakeCompilerProjects;
    private SafeFileHandle? _workerGroupObserver;
    internal WorkerBuildRequestChannel? Channel;
    internal OwnedProcessGroup.SuspendedProcessStart? Worker;
    internal bool PreserveArtifacts;
    internal Func<int, IReadOnlyList<int>> LiveDescendantReader = WorkerProcessJobs.ListLiveDescendantProcessIds;
    internal const string Project = "src/Feature/Feature.csproj";
    internal const string Source = "src/Feature/Feature.cs";
    internal const string OtherProject = "src/Other/Other.csproj";
    internal const string OtherSource = "src/Other/Other.cs";

    internal WorkerBuildRequestFixture(bool compilerFailure = false, bool lowIntegrity = false, bool managedHost = false,
        bool goalBranch = false, bool extraProject = false, bool reportWorkerResult = false,
        CompilerMode compilerMode = CompilerMode.Fake, Action<string>? seedRepository = null,
        string? projectHomeDirectory = null, IReadOnlyList<string>? fakeCompilerProjects = null, bool isNonHome = false,
        bool linkedWorktree = false)
    {
        _lowIntegrity = lowIntegrity;
        _compilerFailure = compilerFailure;
        _compilerMode = compilerMode;
        _fakeCompilerProjects = fakeCompilerProjects ?? [Project];
        RepositoryRoot = Path.Combine(Root, "repository");
        if (isNonHome)
        {
            var workspace = OrchestratorWorkspace.ForProject("fixture", RepositoryRoot, dataRootDirectory: Root);
            TargetHome = WorkerTargetHomeFactory.For(OrchestratorHome.ForInstallRoot(AppContext.BaseDirectory), workspace);
        }
        try
        {
            Directory.CreateDirectory(Path.Combine(RepositoryRoot, "src", "Feature"));
            // Restore must not read the executor's inherited profile configuration: its
            // NuGet directory may deny access to the deliberately low-integrity compiler.
            // These SDK-only projects need no feeds; keep restore inputs in the candidate
            // so linked worktrees use the same fixture-owned configuration too.
            File.WriteAllText(Path.Combine(RepositoryRoot, "NuGet.Config"),
                "<configuration><packageSources><clear /></packageSources></configuration>");
            File.WriteAllText(Path.Combine(RepositoryRoot, "Directory.Build.props"), """
                <Project>
                  <PropertyGroup>
                    <RestoreConfigFile>$(MSBuildThisFileDirectory)NuGet.Config</RestoreConfigFile>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(RepositoryRoot, Project), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(RepositoryRoot, Source), "public sealed class Feature { }");
            if (extraProject)
            {
                Directory.CreateDirectory(Path.Combine(RepositoryRoot, "src", "Other"));
                File.WriteAllText(Path.Combine(RepositoryRoot, OtherProject),
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
                File.WriteAllText(Path.Combine(RepositoryRoot, OtherSource), "public sealed class Other { }");
            }
            seedRepository?.Invoke(RepositoryRoot);
            var seedFallbackReason = WorkerBuildRepositorySeed.WriteOrDescribeFallback(RepositoryRoot);
            if (seedFallbackReason is not null)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"Worker-build seed fell back to Git. {seedFallbackReason}");
                SeedWithGit();
            }
            var task = new TaskSpec(TaskId.New(), "Implement fixture", AgentRole.Developer);
            var goal = Kernel.CreateGoal("Host worker build fixture", [task]);
            var agent = new AgentDefinition(new AgentId("fixture-worker"), "Fixture worker", AgentRole.Developer,
                new ModelProfile("OpenAI", "fixture", ModelCapability.Text, SubscriptionMode.ApiKey));
            Kernel.ActivateGoal(goal.Id, [agent]);
            GoalId = goal.Id;
            TaskId = task.Id;
            if (reportWorkerResult || linkedWorktree)
            {
                // Completion inspects a linked goal worktree, including its .git file.
                // Keep the seed repository and shared git metadata fixture-owned too.
                var worktree = GoalWorktreeLayout.WorktreePath(RepositoryRoot, GoalId);
                Git("worktree", "add", "-b", GoalWorktreeLayout.BranchName(GoalId), worktree, "HEAD");
                RepositoryRoot = worktree;
            }
            else if (goalBranch) Git("switch", "-c", GoalWorktreeLayout.BranchName(GoalId));
            var at = DateTimeOffset.UtcNow;
            // Managed workers need the same pre-built App output as RunHelper; executor
            // checkouts do not contain an App build under the source-tree default path.
            var command = managedHost ? "$env:MCG_ORCHESTRATOR_APP_OUTPUT='" + AppContext.BaseDirectory.Replace("'", "''") +
                "'; & '" + Path.Combine(FindRepository(), "scripts", "Invoke-WorkerBuildCheck.ps1").Replace("'", "''") + "' '" + Project + "'" : "fixture-command";
            if (reportWorkerResult)
            {
                if (!managedHost) throw new ArgumentException("Completion output requires a managed native host.");
                var result = string.Join('\n', "WORKER_RESULT:", "files: " + Source,
                    "commands: Invoke-WorkerBuildCheck.ps1", "tests: deferred - host build recorded",
                    "commit: none", "blockers: none", "assigned_scope_complete: true",
                    "model_fit: fixture/native - adequate - composition - owned compilation",
                    "skills: none", "confidence: high", "END_WORKER_RESULT");
                command += "; $buildExit = $LASTEXITCODE; [Console]::WriteLine([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(result)) + "'))); exit $buildExit";
            }
            Kernel.RecordTaskDispatch(GoalId, TaskId, new TaskDispatchRecord("fixture-worker", command, RepositoryRoot, at,
                SandboxLowIntegrity: lowIntegrity));
            WorkerBuildProjectScope.Prepare(RepositoryRoot, GoalId.Value, TaskId.Value, "main");
            WorkerBuildScopeDispatchPreparation.RecordDispatchBaseCommit(Kernel, GoalId, task,
                RepositoryRoot, Git("rev-parse", "HEAD").Trim());
            StatePath = Path.Combine(Root, ".orchestrator", "state.db");
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            _ = StateDbMigrations.EnsureUpToDate(StatePath);
            Storage = new DotnetBuildStorageRoot(Path.Combine(Root, "build-storage"));
            Operations = new(StatePath, reportWorkerResult ? RepositoryRoot : Root, Storage,
                projectHomeDirectory: projectHomeDirectory ?? TargetHome?.ProjectHomeDirectory,
                isNonHome: TargetHome?.UsesSelectedBuildTargets ?? false);
            var prepared = Operations.Prepare(Kernel, GoalId, TaskId);
            using var host = Process.GetCurrentProcess();
            var hostIdentity = WorkerBuildRequestChannel.ReadIdentity(host);
            if (!managedHost) Kernel.RecordTaskProcessStarted(GoalId, TaskId, new TaskProcessRecord(host.Id, command, RepositoryRoot,
                Path.Combine(Root, "host.out.log"), Path.Combine(Root, "host.err.log"), Path.Combine(Root, "host.exit.txt"),
                at, null, null, ProcessIdentityStartedAt: hostIdentity.StartedAt,
                ProcessIdentityImagePath: hostIdentity.ImagePath));
            var intents = new SqliteOperatorIntentStore(Path.Combine(Root, ".orchestrator", "operator-intents.db"), Root);
            var admission = intents.CaptureAdmission(GoalId.Value, TaskId.Value) with { DispatchedAt = at };
            intents.BindPreparedAdmission(admission, at);
            Reference = prepared with { Admission = admission };
            File.AppendAllText(Path.Combine(RepositoryRoot, Source), compilerFailure ? "\nthis is invalid C#;" : "\npublic sealed class Added { }");
            Save();
        }
        catch (Exception setup)
        {
            try { Dispose(); }
            catch (Exception cleanup) { throw new AggregateException("Worker build fixture setup and cleanup failed.", setup, cleanup); }
            throw;
        }
    }

    private void SeedWithGit()
    {
        Git("init", "-b", "main");
        Git("config", "user.email", WorkerBuildRepositorySeed.Email);
        Git("config", "user.name", WorkerBuildRepositorySeed.Name);
        File.WriteAllText(Path.Combine(RepositoryRoot, ".git", "info", "exclude"), WorkerBuildRepositorySeed.Excludes);
        Git("add", ".");
        Git("commit", "-m", WorkerBuildRepositorySeed.Message);
    }

    internal WorkerBuildRequestHost Host(Action<WorkerBuildInvocation>? observe = null,
        Func<DeveloperCompletionStructuralFindings>? structuralEvaluator = null,
        WorkerBuildNuGetPrefetch? nuGetPrefetch = null) => new(Reference, Time,
        TimeSpan.FromMinutes(5), invocation => { lock (Observed) Observed.Add(invocation); observe?.Invoke(invocation); }, Storage,
        launchOverride: LaunchOverride, structuralEvaluator: structuralEvaluator, nuGetPrefetch: nuGetPrefetch);

    internal string InvocationLogDirectory(string invocationId) => Path.Combine(
        DotnetBuildEnvironmentManager.GoalArtifactsPath(GoalId, Storage), "worker-host-builds", invocationId);

    internal Func<string, ProcessStartInfo, ProcessStartInfo>? LaunchOverride =>
        _compilerMode == CompilerMode.Real ? null : FakeCompilerStartInfo;

    private ProcessStartInfo FakeCompilerStartInfo(string project, ProcessStartInfo compiler)
    {
        Assert.Contains(project, _fakeCompilerProjects);
        var untilStopped = _compilerMode == CompilerMode.FakeUntilStopped;
        var info = new ProcessStartInfo(untilStopped ? WorkerShell.Executable : Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = compiler.WorkingDirectory
        };
        info.Environment.Clear();
        foreach (var variable in compiler.Environment) info.Environment[variable.Key] = variable.Value;
        if (untilStopped)
        {
            // Never complete on a timer: only the host's owned-group stop ends this child.
            const string command = "$gate = [Threading.ManualResetEvent]::new($false); $null = $gate.WaitOne()";
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) }) info.ArgumentList.Add(arg);
        }
        else
        {
            // cmd parses the raw /c tail. Escape the arrow and keep separators tight to avoid trailing spaces.
            info.Arguments = _compilerFailure
                ? "/d /c echo Feature.cs(2,1): error CS1002: ; expected& exit 1"
                : "/d /c echo Feature -^> bin/Debug/net10.0/Feature.dll& echo Build succeeded.& exit 0";
        }
        return info;
    }

    internal void AssertCompilerImages(WorkerBuildInvocation invocation) =>
        AssertCompilerImages(invocation, _compilerMode switch
        {
            CompilerMode.Real => "dotnet",
            CompilerMode.Fake => "cmd",
            CompilerMode.FakeUntilStopped => Path.GetFileNameWithoutExtension(WorkerShell.Executable),
            _ => throw new ArgumentOutOfRangeException(nameof(_compilerMode))
        });

    internal void AssertCompilerImages(WorkerBuildInvocation invocation, string expectedImage) =>
        Assert.All(invocation.Children ?? [], child => Assert.Equal(
            expectedImage,
            Path.GetFileNameWithoutExtension(child.ImagePath), ignoreCase: true));

    internal async Task<WorkerBuildInvocation> RunHelper(Action<WorkerBuildInvocation>? observe = null, bool assertAdapterExit = true,
        string? command = null, Func<DeveloperCompletionStructuralFindings>? structuralEvaluator = null,
        IWorkerBuildRequestService? service = null, bool applyJournals = true)
    {
        Channel = new WorkerBuildRequestChannel(RepositoryRoot, new RecordingService(service ?? Host(observe, structuralEvaluator), Responses));
        var helper = Path.Combine(FindRepository(), "scripts", "Invoke-WorkerBuildCheck.ps1");
        var start = new ProcessStartInfo(WorkerShell.Executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = RepositoryRoot };
        start.Environment["MCG_ORCHESTRATOR_APP_OUTPUT"] = AppContext.BaseDirectory;
        var workerTemp = Path.Combine(Root, "worker-temp");
        Directory.CreateDirectory(workerTemp);
        start.Environment["TEMP"] = workerTemp;
        start.Environment["TMP"] = workerTemp;
        if (_lowIntegrity) Assert.True(new IcaclsIntegrityLabeler().SetIntegrity(workerTemp, "(OI)(CI)L", recursive: true));
        var arguments = command is null ? new[] { "-NoProfile", "-NonInteractive", "-File", helper, Project }
            : new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        Worker = OwnedProcessGroup.StartSuspendedContainedWithFileCapture(start, Path.Combine(Root, "worker.out.log"), Path.Combine(Root, "worker.err.log"));
        if (!Worker.Group.TryDuplicateAccountingHandle(out _workerGroupObserver))
            throw new InvalidOperationException("Worker fixture could not retain its owned job observer before resume.");
        Channel.Register(Worker.Process, Worker.Group);
        if (_lowIntegrity) Worker.LowerIntegrityBeforeResume();
        Worker.Resume();
        // Hang-only failsafe: actual completion/outcome, never elapsed time, determines the verdict.
        await Worker.WaitForOwnedExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(4));
        Channel.Dispose();
        Channel = null;
        if (applyJournals) ApplyJournals();
        var invocations = applyJournals
            ? Operations.Load(GoalId.Value).GetTask(GoalId, TaskId).WorkerBuildInvocations
            : ReadJournaledInvocations();
        Assert.True(invocations.Count > 0, DescribeHostBuildDiagnostics());
        var invocation = command is null ? Assert.Single(invocations) : invocations[^1];
        if (assertAdapterExit) Assert.Equal(Responses[^1].ExitCode, Worker.TryReadOwnedExitCode());
        AssertCompilerImages(invocation);
        return invocation;
    }

    internal WorkerBuildInvocationJournal Journal => new(StatePath, Reference.ExecutionDirectory, GoalId, TaskId);

    internal IReadOnlyList<WorkerBuildInvocation> ReadJournaledInvocations()
    {
        var journal = Journal;
        return journal.WithTaskLock(journal.ReadLatest);
    }

    internal void ApplyJournals() => Operations.ApplyWorkerBuildJournals(GoalId, TaskId);

    private sealed record RecordingService(IWorkerBuildRequestService Inner, List<WorkerBuildResponse> Responses) : IWorkerBuildRequestService
    {
        public async Task<WorkerBuildResponse> ExecuteAsync(WorkerBuildRequest request, WorkerBuildProcess worker, CancellationToken lifetime)
        {
            var response = await Inner.ExecuteAsync(request, worker, lifetime);
            Responses.Add(response);
            return response;
        }
    }

    internal WorkerBuildConsumption Consume() => Operations.Consume(Kernel, GoalId, TaskId, [Source], [Source]);

    internal static void SeedSizePolicy(string root, bool aggregate = false)
    {
        var path = Path.Combine(root, SourceSizeRatchet.SourcePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (aggregate)
            File.WriteAllText(Path.Combine(root, Source), "public sealed partial class Feature { }");
        File.WriteAllText(path, $"new SourceSizeCeiling(\"{Source}\", {(aggregate ? 100 : 1)})\n" +
            (aggregate ? "new SourceClassCeiling(\"Feature\", 1, 1)\n" : ""));
    }

    internal void AssertSlotsFree()
    {
        var environment = DotnetBuildEnvironmentManager.CreateAttempt(GoalId, "structural-capacity-probe",
            storageRoot: Storage, repositoryRoot: RepositoryRoot);
        var first = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
            DotnetBuildEnvironmentManager.TryAcquireFirstAvailableBuildPermit(environment, TimeSpan.Zero, CancellationToken.None));
        using var firstLease = first.Lease;
        var second = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
            DotnetBuildEnvironmentManager.TryAcquireFirstAvailableBuildPermit(environment, TimeSpan.Zero, CancellationToken.None));
        using var secondLease = second.Lease;
        Assert.NotEqual(first.Lease.Environment.BuildPermitIndex, second.Lease.Environment.BuildPermitIndex);
    }
    internal void Save() => new SqliteOrchestratorStateRepository(StatePath).SaveAsync(Kernel).GetAwaiter().GetResult();

    // Copy bounded, attributable diagnostics into the test receipt before successful custody
    // cleanup removes this fixture's tree. Logs explain failures; they never authorize builds.
    internal string DescribeHostBuildDiagnostics(string? hostDiagnosticPath = null)
    {
        var output = new StringBuilder($"Worker build diagnostics: root='{Root}'; goal={GoalId.Value}; task={TaskId.Value}\n");
        try
        {
            var task = Operations.Load(GoalId.Value).GetTask(GoalId, TaskId);
            output.AppendLine($"task_status={task.Status}; dispatch={Reference.DispatchId}; invocations={task.WorkerBuildInvocations.Count}");
            if (hostDiagnosticPath is not null) AppendTail(hostDiagnosticPath);
            if (task.LastProcess is { } process)
            {
                output.AppendLine($"host={process.ProcessId}/{process.ProcessIdentityStartedAt:O}/'{process.ProcessIdentityImagePath}'; exit={process.ExitCode}");
                AppendTail(process.StandardOutputPath);
                AppendTail(process.StandardErrorPath);
                AppendTail(process.ExitCodePath);
            }
            // These two failing controls each submit exactly one invocation and one project.
            // Bound diagnostic work even if a regression unexpectedly adds more records.
            foreach (var invocation in task.WorkerBuildInvocations.Take(2))
            {
                output.AppendLine($"invocation={invocation.Id}; outcome={invocation.Outcome}; compiler_exit={invocation.CompilerExitCode}; custody_released={invocation.CustodyReleased}; diagnostic={invocation.Diagnostic}");
                output.AppendLine("last_phases=" + string.Join(",", invocation.Observations.TakeLast(20).Select(o => $"{o.Phase}@{o.At:O}")));
                var logs = InvocationLogDirectory(invocation.Id);
                foreach (var (child, index) in (invocation.Children ?? []).Take(2).Select((child, index) => (child, index)))
                {
                    output.AppendLine($"compiler={child.Pid}/{child.StartedAt:O}/'{child.ImagePath}'");
                    AppendTail(Path.Combine(logs, $"{index}.out.log"));
                    AppendTail(Path.Combine(logs, $"{index}.err.log"));
                }
            }
            if (Worker is not null)
            {
                AppendTail(Path.Combine(Root, "worker.out.log"));
                AppendTail(Path.Combine(Root, "worker.err.log"));
            }
        }
        catch (Exception error) { output.AppendLine($"Diagnostic snapshot unavailable: {error.GetType().Name}: {error.Message}"); }
        return output.ToString();

        void AppendTail(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                output.AppendLine($"log='{path}'; bytes={stream.Length}; tail_chars<=4096");
                if (stream.Length > 4096)
                {
                    // A repeated MSBuild stack can push its original exception out of
                    // the tail. Retain the first diagnostic too, with bounded scan/output.
                    using var prefixReader = new StreamReader(stream, leaveOpen: true);
                    var prefix = new char[65536];
                    var scanned = new string(prefix, 0, prefixReader.ReadBlock(prefix, 0, prefix.Length));
                    var first = scanned.IndexOf(": error ", StringComparison.OrdinalIgnoreCase);
                    var exception = scanned.IndexOf("Exception", StringComparison.Ordinal);
                    if (first < 0 || (exception >= 0 && exception < first)) first = exception;
                    if (first >= 0)
                    {
                        first = scanned.LastIndexOf('\n', first) + 1;
                        output.AppendLine("first_error_or_exception_chars<=2048; scan_chars<=65536");
                        output.AppendLine(scanned.Substring(first, Math.Min(2048, scanned.Length - first)));
                    }
                    else output.AppendLine("first_error_or_exception=not-found-in-initial-65536-chars");
                }
                stream.Seek(Math.Max(0, stream.Length - 4096), SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                var tail = new char[4096];
                output.AppendLine(new string(tail, 0, reader.ReadBlock(tail, 0, tail.Length)));
            }
            catch (Exception error) { output.AppendLine($"log='{path}'; unavailable={error.GetType().Name}: {error.Message}"); }
        }
    }

    internal string Git(params string[] arguments)
    {
        var result = GitCli.RunForRepository(RepositoryRoot, arguments);
        Assert.True(result.Succeeded, result.Error);
        return result.Output;
    }

    internal static string FindRepository() => VerifiedRepositoryRoot.Find();

    public void Dispose()
    {
        List<Exception> failures = [];
        void Attempt(string phase, Action action)
        {
            try { action(); }
            catch (Exception error) { failures.Add(new InvalidOperationException($"Fixture {phase} failed at '{Root}'.", error)); }
        }

        Attempt("cancellation", Lifetime.Cancel);
        var workerProcessId = Worker?.Process.Id;
        var exited = Worker is null;
        if (Worker is not null)
        {
            Attempt("owned exit confirmation", () =>
            {
                // The worker-exit controls may already have closed Group. Keep an independent
                // observer from before resume, so teardown still proves the whole job exited.
                bool groupEmpty;
                if (_workerGroupObserver is { IsClosed: false, IsInvalid: false })
                {
                    Worker.Group.Kill();
                    groupEmpty = OwnedProcessGroup.WaitForJobExit(_workerGroupObserver, TimeSpan.FromSeconds(10));
                }
                else groupEmpty = Worker.Group.TerminateAndConfirmEmpty(TimeSpan.FromSeconds(10));
                var workerExited = Worker.WaitForOwnedExit(TimeSpan.FromSeconds(10));
                exited = groupEmpty && workerExited;
                if (!exited) throw new InvalidOperationException("Owned worker/descendant termination is unconfirmed; retain fixture artifacts.");
            });
        }
        Attempt("channel disposal", () => Channel?.Dispose());
        Attempt("worker disposal", () => Worker?.Dispose());
        Attempt("job observer disposal", () => _workerGroupObserver?.Dispose());
        Attempt("lifetime disposal", Lifetime.Dispose);
        // Git's loose objects are read-only on Windows. Use the shared bounded cleanup,
        // and never replace a process-custody failure with a recursive-delete failure.
        if (!PreserveArtifacts && exited && failures.Count == 0)
            Attempt("directory cleanup", () => SharedTestSupport.RemoveTempDirectory(Root));
        if (failures.Count != 0)
            throw new AggregateException($"Worker build fixture cleanup failed. {SharedTestSupport.DescribeResidual(Root)}" +
                WorkerBuildFixtureHolderReport.Describe(workerProcessId, Root, LiveDescendantReader), failures);
    }

    internal sealed class FixtureTime : TimeProvider
    {
        private readonly ManualStewardTimeProvider _timers = new();
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private long _timestamp;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        internal Action<TimeSpan>? TimerScheduled;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _timers.CreateTimer(callback, state, dueTime, period);
            TimerScheduled?.Invoke(dueTime);
            return timer;
        }
        internal void Advance(TimeSpan by)
        {
            _now += by;
            Interlocked.Add(ref _timestamp, by.Ticks);
            _timers.Advance(by);
        }
    }
}

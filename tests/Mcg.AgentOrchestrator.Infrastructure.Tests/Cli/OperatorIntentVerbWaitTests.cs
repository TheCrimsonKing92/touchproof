using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each row owns its workspace, and console capture and polling are async-local.
public sealed class OperatorIntentVerbWaitTests : CliTaskQueryTestSupport
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private const string ClaimOwner = "wait-test";
    private const string Candidate = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    internal static IReadOnlyList<string> SubmissionPaths { get; } =
    [
        "goal-priority", "goal-isolation", "cancel-dispatch",
        "provider-reset-goal", "provider-reset-workspace", "gate-cancel", OperatorIntentVerbs.AttributionResolve,
        "obligation-rebind-class", "obligation-rebind-selector", "repair-multi-repository-landing",
        "integration-scope", "approve-policy-change", "progress", "retry", "verify-manual", "adjudicate",
        "criterion-evidence-map", "criterion-evidence-map-batch", "criterion-evidence-record",
        "criterion-evidence-supersede", "criterion-evidence-repair", "criterion-evidence-rephase",
        "lesson-record", "lesson-retire", "escape-record", "directive-record", "directive-retire",
        "directive-handoff", "executor-set-slots", "executor-set-enabled", "focused-evidence-set",
        "experiment-apply-flag", "epic-outcome-define", "epic-outcome-record", "repair-task-graph", "add-task"
    ];

    public static TheoryData<string> Paths => new(SubmissionPaths);

    public static TheoryData<string, string> ValidationRows
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var command in SubmissionPaths.Select(Command).Distinct(StringComparer.Ordinal))
            {
                data.Add(command, "--wait");
                data.Add(command, "--wait=45");
            }
            return data;
        }
    }

    public static TheoryData<string, OperatorIntentStatus> TerminalRows
    {
        get
        {
            var data = new TheoryData<string, OperatorIntentStatus>();
            foreach (var path in SubmissionPaths)
            {
                data.Add(path, OperatorIntentStatus.Applied);
                data.Add(path, OperatorIntentStatus.Rejected);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ValidationRows))]
    public void Wait_flag_validates_and_usage_lists_it(string command, string flag)
    {
        var tokens = command.Split(' ');
        CliCommandHelp.ThrowIfInvalidFlags([.. tokens, flag]);
        Assert.Contains("[--wait[=<seconds>]]", Usage(tokens), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(TerminalRows))]
    public async Task Wait_prints_terminal_outcome_and_exit_code(string path, OperatorIntentStatus status)
    {
        using var fixture = new Fixture(path);
        await fixture.Initialize();
        var clock = new PollClock();
        var started = clock.GetUtcNow();
        var outcome = $"fixture outcome {status}";
        using var polling = OperatorIntentSubmissionWait.Push(clock, PollInterval, delay =>
        {
            Assert.Equal(started, clock.GetUtcNow());
            var pending = fixture.ReadIntents().GetAwaiter().GetResult();
            fixture.AssertIntents(pending, OperatorIntentStatus.Pending);
            var claimedIds = new List<string>();
            foreach (var intent in pending)
            {
                var claimed = Assert.IsType<OperatorIntentRecord>(
                    fixture.Store.ClaimNextAsync(intent.GoalId, ClaimOwner).GetAwaiter().GetResult());
                claimedIds.Add(claimed.Id);
                fixture.Store.CompleteAsync(claimed.Id, ClaimOwner, status, outcome, started + delay)
                    .GetAwaiter().GetResult();
            }
            Assert.Equal(pending.Select(intent => intent.Id).Order(), claimedIds.Order());
            clock.Advance(delay);
        });

        var result = fixture.Run("--wait");
        Assert.True(result.Error.Length == 0, result.Error);
        Assert.Equal(status == OperatorIntentStatus.Applied ? 0 : 2, result.ExitCode);
        Assert.Equal(started + PollInterval, clock.GetUtcNow());
        var intents = await fixture.ReadIntents();
        fixture.AssertIntents(intents, status);
        var lines = result.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var lastQueued = Array.FindLastIndex(lines, line => line.StartsWith("Operator intent queued:", StringComparison.Ordinal));
        Assert.Equal(intents.Count, lines.Count(line => line.StartsWith("Operator intent queued:", StringComparison.Ordinal)));
        foreach (var intent in intents)
        {
            Assert.Contains(lines, line => line.StartsWith($"Operator intent queued: id={intent.Id} ", StringComparison.Ordinal));
            var terminal = Assert.Single(lines, line => line.StartsWith($"Operator intent {intent.Id}: verb={intent.Verb} ",
                StringComparison.Ordinal));
            Assert.True(Array.IndexOf(lines, terminal) > lastQueued, result.Output);
            Assert.Contains($"status={status} ", terminal, StringComparison.Ordinal);
            Assert.EndsWith($"outcome={outcome}", terminal, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Wait_with_json_raises_usage_error_before_enqueue(string path)
    {
        using var fixture = new Fixture(path);
        await fixture.Initialize();
        using var polling = OperatorIntentSubmissionWait.Push(new PollClock(), PollInterval,
            _ => throw new InvalidOperationException("An invalid submission reached polling."));

        var usage = path == "criterion-evidence-rephase" ? CliCommandHelp.CriterionEvidenceRephaseUsage
            : Usage(Command(path).Split(' '));
        var result = fixture.Run("--wait", "--json");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal($"Error: {usage}", result.Error.TrimEnd());
        Assert.Empty(result.Output);
        Assert.Empty(await fixture.ReadIntents());
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Without_wait_returns_after_queued_line_without_polling(string path)
    {
        using var fixture = new Fixture(path);
        await fixture.Initialize();
        using var polling = OperatorIntentSubmissionWait.Push(new PollClock(), PollInterval,
            _ => throw new InvalidOperationException("The no-wait submission reached polling."));

        var result = fixture.Run();
        Assert.True(result.Error.Length == 0, result.Error);
        Assert.Equal(0, result.ExitCode);
        var intents = await fixture.ReadIntents();
        fixture.AssertIntents(intents, OperatorIntentStatus.Pending);
        foreach (var intent in intents)
        {
            Assert.Contains($"Operator intent queued: id={intent.Id} ", result.Output, StringComparison.Ordinal);
            Assert.DoesNotContain($"Operator intent {intent.Id}:", result.Output, StringComparison.Ordinal);
        }
    }

    private static string Usage(string[] command)
    {
        var diagnostic = Assert.Throws<ArgumentException>(() =>
            CliCommandHelp.ThrowIfInvalidFlags([.. command, "--unknown-wait-test-option"])).Message;
        var index = diagnostic.IndexOf("Usage: ", StringComparison.Ordinal);
        Assert.True(index >= 0, diagnostic);
        return diagnostic[index..];
    }

    internal static string Command(string path) => path switch
    {
        "provider-reset-goal" or "provider-reset-workspace" => "provider-reset",
        "obligation-rebind-class" or "obligation-rebind-selector" => "obligation-rebind",
        "criterion-evidence-map-batch" => "criterion-evidence-map",
        "lesson-record" => "lesson record",
        "lesson-retire" => "lesson retire",
        "escape-record" => "escape record",
        "directive-record" => "directive record",
        "directive-retire" => "directive retire",
        "directive-handoff" => "directive handoff",
        _ => path
    };

    internal sealed class PollClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan delay) => _now += delay;
    }

    internal sealed record Result(int ExitCode, string Output, string Error);

    internal sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory();
        private readonly string _path;
        private readonly OrchestratorWorkspace _workspace;
        private readonly AgentOrchestratorKernel _kernel = new();
        private readonly Goal _goal;
        private readonly string _textFile;
        private readonly IModelProviderRegistry _providers = new InMemoryModelProviderRegistry([]);
        private readonly SqliteOrchestratorStateRepository _repository;
        private IReadOnlyList<AgentDefinition> _agents = AgentCatalog.Default().Agents;
        private WorkerProfileCatalog _profiles = WorkerProfileCatalog.Default();
        private string _reference = "";
        internal SqliteOperatorIntentStore Store { get; }

        internal Fixture(string path)
        {
            _path = path;
            _workspace = OrchestratorWorkspace.ForDirectory(_root);
            _textFile = Path.Combine(_root, "operator.txt");
            File.WriteAllText(_textFile, "Operator checked the outcome.");
            StateDbMigrations.EnsureUpToDate(_workspace.SqliteStatePath);
            _repository = new SqliteOrchestratorStateRepository(_workspace.SqliteStatePath);
            Store = SqliteOperatorIntentStore.ForDirectories(_workspace.OrchestratorDirectory, _workspace.LogDirectory);
            _goal = CreateGoal();
        }

        private Goal CreateGoal()
        {
            if (Command(_path) == "provider-reset")
            {
                _agents = [new AgentDefinition(new AgentId("xai-tester"), "xAI tester", AgentRole.Tester,
                    new ModelProfile("xAI", "grok-4.7", ModelCapability.Text | ModelCapability.Code | ModelCapability.ToolUse,
                        SubscriptionMode.ApiKey, "high"),
                    ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
                    Subscription: new SubscriptionLaunchProfile("grok-cli", "grok-4.7", "high"),
                    IsProviderRoutingConstrained: true)];
                var source = _kernel.CreateGoal("Provider hold source", [new TaskSpec(TaskId.New(), "Verify", AgentRole.Tester)]);
                _kernel.ActivateGoal(source.Id, _agents);
                var at = DateTimeOffset.UtcNow;
                var task = source.Tasks.Single().Id;
                _kernel.RecordTaskDispatch(source.Id, task, new("grok-cli", "grok", _root, at, ProviderName: "xAI"));
                const string stderr = "API error (status 402 Payment Required): Grok Build usage balance exhausted";
                _kernel.RecordTaskVerification(source.Id, task, new("grok", _root, 1, "", stderr, at.AddSeconds(1),
                    ProviderFailureKind: WorkerProviderCatalog.Default().ResolveProfile("grok-cli").ParseOutcome(new(1, "", stderr)),
                    DispatchStartedAt: at));
                if (_path == "provider-reset-workspace")
                    _kernel.ReplaceGoalWithSnapshot(_kernel.ExportGoalSnapshot(source.Id) with { Status = GoalStatus.Completed });
                return _kernel.GetGoal(source.Id);
            }

            if (_path.StartsWith("criterion-evidence-", StringComparison.Ordinal))
            {
                var criterionGoal = _kernel.CreateGoal("Criterion evidence submission");
                _kernel.RecordGoalRefinement(criterionGoal.Id, new RefinedSpec("Mapped criteria",
                    ["First requirement", "Second requirement"], VerificationClass.TestVerifiable, [], []));
                return criterionGoal;
            }

            var goal = _kernel.CreateGoal("Operator intent submission", [new TaskSpec(TaskId.New(), "Do work", AgentRole.Developer)]);
            _kernel.ActivateGoal(goal.Id, _agents);
            var taskId = goal.Tasks.Single().Id;
            if (_path == "cancel-dispatch")
            {
                var at = DateTimeOffset.UtcNow;
                _kernel.RecordTaskDispatch(goal.Id, taskId, new TaskDispatchRecord("worker", "worker command", _root, at));
                _kernel.RecordTaskProcessStarted(goal.Id, taskId, new TaskProcessRecord(4242, "worker command", _root,
                    Path.Combine(_root, "out.log"), Path.Combine(_root, "err.log"), Path.Combine(_root, "missing-exit"),
                    at, null, null));
            }
            else if (_path is "progress" or "retry" or "verify-manual" or "adjudicate")
                _kernel.ReportTaskProgress(goal.Id, taskId, WorkTaskStatus.Failed, "Fixture task failed");
            return goal;
        }

        internal async Task Initialize()
        {
            await _repository.SaveAsync(_kernel);
            if (_path is "executor-set-slots" or "executor-set-enabled")
            {
                var path = RemoteLaneExecutorConfiguration.ResolveStorePath(_workspace.ExecutionDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, """
                    {
                      "executors": [
                        {
                          "id": "mcg-exec-1", "slots": 3, "leaseSeconds": 60, "transport": "ssh",
                          "runnerAlias": "runner-1", "adminAlias": "admin-1", "remoteRepository": "C:/repo",
                          "pollSeconds": 10, "occupancyProbe": true
                        }
                      ],
                      "focusedEvidence": { "mode": "shadow", "sampleEvery": 1, "graceSeconds": 300 },
                      "lanes": ["*"],
                      "machineLocalResourceKeys": ["key1", "key2", "key3", "key4"]
                    }
                    """);
            }
            else if (_path == "experiment-apply-flag")
            {
                var experiment = await new ExperimentStore(_workspace.ExperimentStorePath)
                    .AddAsync(CliCommandTestsExperiments.Spec() with
                    {
                        Intervention = new(ExperimentInterventionKind.ConfigFlag, "Trial a conductor boolean",
                            new(ExperimentFlagFileKind.ConductorPolicy, "buildGcConserveMemory", true))
                    });
                _reference = experiment.Id;
            }
            else if (_path is "epic-outcome-define" or "epic-outcome-record")
            {
                var epic = await new PortfolioStore(_workspace.PortfolioStorePath).AddEpicAsync("Epic outcome");
                _reference = epic.Id;
                if (_path == "epic-outcome-define")
                {
                    var definition = new EpicOutcomeDefinition(1, 0, "Service outcome",
                        [new("service", "Owner observes service behavior", "file-sha256", "owner-receipt")]);
                    File.WriteAllText(PayloadFile, JsonSerializer.Serialize(definition, EpicOutcomeContract.JsonOptions));
                }
                else
                {
                    var evidence = new EpicOutcomeEvidence(1, 1, "service", 0, true, DateTimeOffset.UnixEpoch,
                        new("file-sha256", _textFile, "owner-receipt",
                            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_textFile)))));
                    File.WriteAllText(PayloadFile, JsonSerializer.Serialize(evidence, EpicOutcomeContract.JsonOptions));
                }
            }
            else if (_path == "repair-task-graph")
            {
                var plan = new TaskGraphRepairOperatorIntentPayload([new("Researcher", "Research evidence", "Developer")]);
                File.WriteAllText(PayloadFile, JsonSerializer.Serialize(plan, OperatorIntentJson.Options));
            }
        }

        private string PayloadFile => Path.Combine(_root, "payload.json");

        private string[] Arguments()
        {
            var goal = _goal.Id.Value[..8];
            var text = _textFile;
            var evidence = "operator-evidence:" + text;
            string[] criterion = [Command(_path), "--goal", goal];
            return _path switch
            {
                "goal-priority" => [_path, goal, "normal"],
                "goal-isolation" => [_path, goal, "solo"],
                "cancel-dispatch" => [_path, "1"],
                "provider-reset-goal" or "provider-reset-workspace" => ["provider-reset", "xAI",
                    "2030-12-03T12:00:00Z", "--text-file", text],
                "gate-cancel" => [_path, goal, "--text-file", text],
                OperatorIntentVerbs.AttributionResolve =>
                    [_path, goal, AttributionResolutionOperatorIntentPayload.Inherited, "--text-file", text, "--evidence", evidence],
                "obligation-rebind-class" => ["obligation-rebind", goal, "OldTests", "NewTests", "--text-file", text],
                "obligation-rebind-selector" => ["obligation-rebind", goal, "--selector", "old selector", "--to", "new selector", "--text-file", text],
                "repair-multi-repository-landing" => [_path, goal],
                "integration-scope" => [_path, goal, Guid.NewGuid().ToString("N"), Candidate, new string('b', 40),
                    "approve", "--path", "src/A.cs", "--text-file", text, "--idempotency-key", "scope-approval"],
                "approve-policy-change" => [_path, goal, Candidate, "--text-file", text],
                "progress" => [_path, "1", "running", "--text-file", text],
                "retry" => [_path, "1", "--text-file", text],
                "verify-manual" => [_path, "1", "passed", "--text-file", text],
                "adjudicate" => [_path, "1", "close", "--text-file", text, "--evidence", "receipt-1"],
                "criterion-evidence-map" => [.. criterion, "--criterion", "1", "operator", "observation", "finding", Candidate],
                "criterion-evidence-map-batch" => [.. criterion, "--criterion", "1,2", "operator", "observation", "finding", Candidate],
                "criterion-evidence-record" => [.. criterion, "criterion-v1-0", "operator", Candidate, "receipt", "observation", "passed", "Checked"],
                "criterion-evidence-supersede" => [.. criterion, "criterion-v1-0", "--reason-file", text],
                "criterion-evidence-repair" => [.. criterion, "malformed", "--criterion", "1", "operator", "observation", "finding", Candidate, "Repair"],
                "criterion-evidence-rephase" => [.. criterion, "criterion-v1-0", "runtime", "activation checked", "promoted service", "check later"],
                "lesson-record" => ["lesson", "record", "--situation", "Run failed", "--rule", "Read receipt", "--evidence", evidence],
                "lesson-retire" => ["lesson", "retire", "existing-lesson", "--reason", "Outdated", "--evidence", evidence],
                "escape-record" => ["escape", "record", "--goal", goal, "--reason", "Escaped defect", "--evidence", evidence],
                "directive-record" => ["directive", "record", "--kind", "intake", "--text-file", text],
                "directive-retire" => ["directive", "retire", "existing-directive", "--reason", "Outdated"],
                "directive-handoff" => ["directive", "handoff", "--note", "Checked"],
                "executor-set-slots" => [_path, "mcg-exec-1", "2"],
                "executor-set-enabled" => [_path, "mcg-exec-1", "false"],
                "focused-evidence-set" => [_path, "--mode", "shadow"],
                "experiment-apply-flag" => [_path, _reference],
                "epic-outcome-define" or "epic-outcome-record" => [_path, _reference, "--text-file", PayloadFile],
                "repair-task-graph" => [_path, "--plan-file", PayloadFile],
                "add-task" => [_path, "Researcher", "Research evidence", "--before-role", "Developer"],
                _ => throw new ArgumentOutOfRangeException(nameof(_path))
            };
        }

        internal async Task<IReadOnlyList<OperatorIntentRecord>> ReadIntents() =>
            [.. await Store.ListForGoalAsync(_goal.Id.Value), .. await Store.ListForGoalAsync(OperatorIntentScopes.Workspace)];

        internal void AssertIntents(IReadOnlyList<OperatorIntentRecord> intents, OperatorIntentStatus status)
        {
            var expectedVerb = _path is "add-task" ? OperatorIntentVerbs.TaskGraphRepair : Command(_path).Replace(' ', '-');
            var workspaceScope = _path is "provider-reset-workspace" or "lesson-record" or "lesson-retire" or "escape-record"
                or "directive-record" or "directive-retire" or "directive-handoff" or "executor-set-slots"
                or "executor-set-enabled" or "focused-evidence-set" or "experiment-apply-flag" or "epic-outcome-define" or "epic-outcome-record";
            Assert.Equal(_path == "criterion-evidence-map-batch" ? 2 : 1, intents.Count);
            Assert.All(intents, intent =>
            {
                Assert.Equal(expectedVerb, intent.Verb);
                Assert.Equal(workspaceScope ? OperatorIntentScopes.Workspace : _goal.Id.Value, intent.GoalId);
                Assert.Equal(status, intent.Status);
            });
        }

        internal Result Run(params string[] flags)
        {
            string[] args = [.. Arguments(), .. flags];
            var exitCode = -1;
            using var output = new StringWriter();
            using var error = new StringWriter();
            void RunCommand()
            {
                try
                {
                    var parts = CliArgumentParser.NormalizeArgs(args);
                    CliCommandHelp.ThrowIfInvalidFlags(parts);
                    exitCode = Execute(parts, output, error);
                }
                catch (CliExitException ex) { exitCode = ex.ExitCode; }
                catch (ArgumentException ex)
                {
                    error.WriteLine($"Error: {ex.Message}");
                    exitCode = 1;
                }
            }

            if (_path is OperatorIntentVerbs.AttributionResolve or "cancel-dispatch")
            {
                // Capture ambient streams separately so ignoring an injected writer fails the test.
                var ambientOutput = CaptureConsole(() => Assert.Empty(AsyncLocalConsoleRouter.CaptureError(RunCommand)));
                Assert.Empty(ambientOutput);
            }
            else
            {
                AsyncLocalConsoleRouter.CaptureTo(
                    () => AsyncLocalConsoleRouter.Error.CaptureLocal(RunCommand, error), output);
            }

            return new(exitCode, output.ToString(), error.ToString());
        }

        private int Execute(IReadOnlyList<string> parts, TextWriter output, TextWriter error)
        {
            switch (parts[0])
            {
                case "gate-cancel": return CliGateCancelCommand.Run(parts, _workspace);
                case OperatorIntentVerbs.AttributionResolve: return CliResolveAttributionCommand.Run(parts, _workspace, output, error);
                case "obligation-rebind": return CliObligationRebindCommand.Run(parts, _workspace);
                case "repair-multi-repository-landing": return CliMultiRepositoryLandingRepairCommand.Run(parts, _workspace);
                case "lesson": return CliLessonCommands.Run(parts, _workspace, output, _root);
                case "escape": return CliEscapeCommands.Run(parts, _workspace, output);
                case "directive": return CliDirectiveCommands.Run(parts, _workspace, output);
                case "executor-set-slots" or "executor-set-enabled" or "focused-evidence-set":
                    return CliExecutorSettingCommands.Run(parts, _workspace, output);
                case "criterion-evidence-map": return CliOperatorIntentRoute.Run(parts, _workspace);
                case "cancel-dispatch":
                    Assert.False(CliCommandHandlers.ExecuteCancelDispatch(parts, ExecutionContext(), Store, _ => { }, output));
                    break;
                case "provider-reset":
                    Assert.False(CliProviderResetCommand.Execute(parts, ExecutionContext(), Store));
                    break;
                case "experiment-apply-flag":
                    Assert.False(CliExperimentFlagCommands.SubmitApply(parts, _workspace));
                    break;
                default:
                    Goal? current = _goal;
                    Assert.False(CliPersistentStateRunner.ExecuteCommand(parts, _repository, _workspace,
                        ref _agents, _providers, ref _profiles, ref current));
                    break;
            }
            return 0;
        }

        private CliExecutionContext ExecutionContext() =>
            new(_kernel, _workspace, _providers, _agents, _profiles, _goal);

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}

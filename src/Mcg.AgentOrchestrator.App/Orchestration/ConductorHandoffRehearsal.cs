namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorHandoffRehearsal(
    IConductorSupervisorProcessHost? processHost = null,
    string? dotnetPath = null,
    TimeSpan? timeout = null,
    TimeProvider? timeProvider = null)
{
    private readonly IConductorSupervisorProcessHost _processHost = processHost ?? new SystemConductorSupervisorProcessHost();

    internal void Run(string successorDll, string commit, string backupDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        backupDirectory = Path.GetFullPath(backupDirectory);
        var binding = Bind(backupDirectory, timeProvider);
        var logsDirectory = Directory.CreateDirectory(Path.Combine(backupDirectory, "rehearsal", "logs")).FullName;
        string[] commandPrefix =
            [dotnetPath ?? Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_DOTNET_PATH") ?? "dotnet", Path.GetFullPath(successorDll)];

        RunStage("setup", ["conductor", "setup", .. binding.SetupArguments]);
        RunStage("self-check", [ConductorSuccessorSelfCheck.SubcommandName, binding.ScratchRoot, binding.StateStorePath,
            commit, Path.Combine(backupDirectory, "agents.json"), Path.Combine(backupDirectory, "workers.json"),
            Path.Combine(backupDirectory, "model-functions.json")]);

        void RunStage(string stage, IReadOnlyList<string> arguments)
        {
            token.ThrowIfCancellationRequested();
            var prefix = Path.Combine(logsDirectory, stage);
            // These one-shot commands report completion through the observed process exit and streams.
            var request = new ConductorSupervisorProcessRequest(arguments, binding.ScratchRoot,
                prefix + ".json", prefix + ".out.log", prefix + ".err.log", commandPrefix,
                AdditionalEnvironment: binding.Environment);
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            ConductorSupervisorProcessResult result;
            try
            {
                result = _processHost.RunAsync(request, linked.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"stage={stage} {ex.Message} {ReadOutput(request)}", ex);
            }

            token.ThrowIfCancellationRequested();
            if (result is not { ExitCode: 0, ExitCodeObserved: true, TerminationConfirmed: true, ForcedStop: false })
                throw new InvalidOperationException($"stage={stage} exit={result.ExitCode} exitObserved={result.ExitCodeObserved} " +
                    $"terminationConfirmed={result.TerminationConfirmed} forcedStop={result.ForcedStop} {ReadOutput(request)}");
        }
    }

    internal static (IReadOnlyList<string> SetupArguments, IReadOnlyDictionary<string, string> Environment,
        string ScratchRoot, string StateStorePath) Bind(string backupDirectory, TimeProvider? timeProvider = null)
    {
        var rehearsalDirectory = Path.Combine(backupDirectory, "rehearsal");
        var scratch = Path.Combine(rehearsalDirectory, "repo");
        var temp = Directory.CreateDirectory(Path.Combine(rehearsalDirectory, "temp")).FullName;
        var config = Directory.CreateDirectory(Path.Combine(scratch, "config")).FullName;
        File.WriteAllText(Path.Combine(config, "acceptance-manifest.json"), """
            {
              "checks": [{ "name": "handoff-rehearsal", "type": "no-op" }],
              "engine": {
                "infrastructureTestLanes": [{ "name": "handoff-rehearsal", "filter": "FullyQualifiedName~ConductorHandoffRehearsal" }]
              }
            }
            """);

        // The registry resolves a relocated default state directory relative to its data root.
        var registry = new OrchestratorProjectRegistry(Path.Combine(rehearsalDirectory, "registry"),
            Path.GetDirectoryName(backupDirectory)!);
        registry.RecordDefaultStateLocation(new(scratch, Path.GetFileName(backupDirectory),
            ".orchestrator.backup-rehearsal", (timeProvider ?? TimeProvider.System).GetUtcNow()));

        const string project = OrchestratorWorkspace.DefaultProjectName;
        const string tenant = OrchestratorWorkspace.DefaultTenantName;
        return ([$"--project={project}", $"--tenant={tenant}", "--repository-root", scratch,
                "--expected-state-directory", backupDirectory, "--disposable-fixture"],
            new Dictionary<string, string>
            {
                [OrchestratorWorkspace.RepoRootEnvironmentVariable] = scratch,
                [OrchestratorHome.EnvironmentVariable] = scratch,
                [OrchestratorProjectRegistry.RegistryHomeEnvironmentVariable] = registry.RegistryDirectory,
                [OrchestratorDataRoot.EnvironmentVariable] = registry.DataRootDirectory,
                [OrchestratorProjectSelection.ProjectEnvironmentVariable] = project,
                [OrchestratorTenantSelection.TenantEnvironmentVariable] = tenant,
                ["TEMP"] = temp,
                ["TMP"] = temp,
                ["TMPDIR"] = temp
            }, scratch, Path.Combine(backupDirectory, "state.db"));
    }

    private static string ReadOutput(ConductorSupervisorProcessRequest request) =>
        $"{ReadLog(request.StderrPath)} {ReadLog(request.StdoutPath)}".Trim();

    private static string ReadLog(string path) => File.Exists(path) ? File.ReadAllText(path) : "";
}

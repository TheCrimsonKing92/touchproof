using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// One background reconciler owns deployment state for the lifetime of a conductor.
internal sealed class ConductorExecutorToolsDeploy(
    string hostStateRoot, string configurationPath, TimeProvider clock,
    Func<string[], string, TimeSpan, CancellationToken, Task<GoalAcceptanceVerifier.CommandResult>> transport,
    Func<int, DateTimeOffset?> startTimeOf, ConductEventLogWriter writer, Func<ExecutorToolsSource?> readMainTools)
{
    private sealed record ManifestRead(DateTimeOffset At, string MainSha, string? Digest);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, ManifestRead> _reads = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Executor, string Digest), DateTimeOffset> _failures = [];
    private readonly Dictionary<(string Executor, string PackageId), DateTimeOffset> _toolFailures = [];
    private readonly Dictionary<string, DateTimeOffset> _listFailures = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastStart;
    private bool _reportedUnavailable;
    internal Task? CurrentRun { get; private set; }

    internal static ConductorExecutorToolsDeploy ForWorkspace(OrchestratorWorkspace workspace, ConductEventLogWriter writer)
    {
        var root = AcceptancePartitionVerdictCache.ResolveHostStateRoot(workspace.ExecutionDirectory);
        return new(root, RemoteLaneExecutorConfiguration.ResolveStorePath(workspace.ExecutionDirectory), TimeProvider.System,
            GoalAcceptanceVerifier.RunRemoteLaneTransportAsync, RemoteExecutorOccupancy.DefaultStartTime, writer,
            () => ExecutorToolsMainSource.Materialize(workspace.ExecutionDirectory, workspace.IntegrationBranch, root, GitCli.Run));
    }

    internal void Evaluate()
    {
        if (CurrentRun is { IsCompleted: false }) return;
        var now = clock.GetUtcNow();
        if (_lastStart is { } last && now - last < TimeSpan.FromMinutes(2)) return;
        _lastStart = now;
        CurrentRun = Task.Run(Run);
    }

    private void Run()
    {
        try
        {
            var entries = RemoteLaneExecutorConfiguration.LoadExecutors(configurationPath).Where(entry =>
                entry.AdmissionEnabled && entry.Transport == "ssh" && entry.AdminAlias is not null && entry.RunRoot is not null).ToArray();
            if (entries.Length == 0) return;
            var checkScriptDigests = entries.Any(entry => entry.ToolsDigestCheck);
            var source = checkScriptDigests ? readMainTools() : null;
            if (checkScriptDigests)
            {
                if (source is null && !_reportedUnavailable)
                    Append("EXECUTOR_TOOLS_DEPLOY outcome=failed reason=main-tools-unavailable main=none");
                _reportedUnavailable = source is null;
            }

            var readBound = TimeSpan.FromSeconds(30);
            var mutationBound = TimeSpan.FromMinutes(2);
            var deploy = new RemoteExecutorToolsDeploy(transport, readBound, mutationBound);
            var diagnostics = new RemoteExecutorDiagnosticTools(transport, readBound, mutationBound, clock);
            foreach (var entry in entries)
            {
                if (RemoteExecutorOccupancy.IsOccupied(hostStateRoot, entry.Id, startTimeOf)) continue;
                var now = clock.GetUtcNow();
                var read = entry.ToolsDigestCheck && source is not null ? ReadManifest(deploy, entry, source, now) : null;
                var attempt = "tools-deploy-" + now.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
                var claims = new List<IDisposable>();
                try
                {
                    for (var slot = 0; slot < entry.Slots; slot++)
                    {
                        var claim = RemoteExecutorOccupancy.TryClaimExclusive(hostStateRoot, entry.Id, slot);
                        if (claim is null) break;
                        claims.Add(claim);
                        RemoteExecutorOccupancy.Claim(hostStateRoot, entry.Id, attempt, slot);
                    }
                    if (claims.Count != entry.Slots) continue;
                    ExecutorToolsDeployResult? script = null;
                    if (source is not null && read is not null &&
                        !string.Equals(read.Digest, source.Digest, StringComparison.OrdinalIgnoreCase) &&
                        !(_failures.TryGetValue((entry.Id, source.Digest), out var failedAt) && now - failedAt < FailureCooldown))
                    {
                        var backup = "tools.bak-" + now.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
                        script = deploy.Deploy(entry, source, backup);
                        if (script.Outcome == "deployed")
                        {
                            _reads[entry.Id] = read with { Digest = script.Readback };
                            script = script with { Backup = script.Backup ?? backup };
                        }
                        else _failures[(entry.Id, source.Digest)] = clock.GetUtcNow();
                    }

                    var report = diagnostics.Reconcile(entry, hostStateRoot, pin =>
                        _toolFailures.TryGetValue((entry.Id, pin.PackageId), out var toolFailedAt) &&
                        clock.GetUtcNow() - toolFailedAt < FailureCooldown);
                    Report(entry.Id, source, read?.Digest, script, report);
                }
                finally
                {
                    for (var slot = 0; slot < claims.Count; slot++)
                    {
                        RemoteExecutorOccupancy.Release(hostStateRoot, entry.Id, attempt, slot);
                        claims[slot].Dispose();
                    }
                }
            }
        }
        catch (Exception) { /* Background deployment must not fail the conductor tick. */ }
    }

    private ManifestRead ReadManifest(RemoteExecutorToolsDeploy deploy, RemoteLaneExecutorEntry entry,
        ExecutorToolsSource source, DateTimeOffset now)
    {
        if (_reads.TryGetValue(entry.Id, out var read) && read.MainSha == source.MainSha && now - read.At < TimeSpan.FromMinutes(10))
            return read;

        var folder = Path.Combine(hostStateRoot, ".orchestrator", "executor-tools-deploy", "manifest-" + entry.Id);
        read = new(now, source.MainSha, deploy.ReadDeployedDigest(entry, folder));
        _reads[entry.Id] = read;
        return read;
    }

    private void Report(string executor, ExecutorToolsSource? source, string? deployedDigest,
        ExecutorToolsDeployResult? script, ExecutorDiagnosticToolsReport diagnostics)
    {
        var changes = new List<string>();
        var failures = new List<ExecutorDiagnosticToolResult>();
        foreach (var tool in diagnostics.Results)
        {
            var key = (executor, tool.Pin.PackageId);
            switch (tool.Status)
            {
                case ExecutorDiagnosticToolStatus.Installed:
                case ExecutorDiagnosticToolStatus.Updated:
                    changes.Add($"{tool.Pin.PackageId}@{tool.Pin.Version}");
                    _toolFailures.Remove(key);
                    break;
                case ExecutorDiagnosticToolStatus.Matching:
                    _toolFailures.Remove(key);
                    break;
                case ExecutorDiagnosticToolStatus.Failed:
                    _toolFailures[key] = tool.FailedAt!.Value;
                    failures.Add(tool);
                    break;
                case ExecutorDiagnosticToolStatus.Deferred:
                case ExecutorDiagnosticToolStatus.Unverified:
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected diagnostic tool status {tool.Status}.");
            }
        }

        var listFailure = diagnostics.ListFailure;
        if (listFailure is null)
        {
            if (diagnostics.Results.All(tool => tool.Status != ExecutorDiagnosticToolStatus.Unverified))
                _listFailures.Remove(executor);
        }
        else
        {
            var now = clock.GetUtcNow();
            if (_listFailures.TryGetValue(executor, out var reportedAt) && now - reportedAt < FailureCooldown)
                listFailure = null;
            else _listFailures[executor] = now;
        }

        var firstFailure = failures.FirstOrDefault();
        if (script is null && firstFailure is null && listFailure is null && changes.Count == 0 &&
            diagnostics.RecoveredElapsedMs is null) return;

        var scriptFailed = script is { Outcome: "failed" };
        var reason = firstFailure is not null ? $"diagnostic-tool-install-failed tool={firstFailure.Pin.PackageId}" :
            scriptFailed ? script!.Reason : listFailure is not null ? "diagnostic-tool-list-failed" : null;
        var outcome = reason is null ? "outcome=deployed" : $"outcome=failed reason={reason}";
        var scriptFields = "";
        var recovery = "";
        var details = new List<string>();
        if (script is not null && source is not null)
        {
            var main = source.MainSha[..Math.Min(12, source.MainSha.Length)];
            if (scriptFailed)
            {
                scriptFields = $" old={script.Previous ?? deployedDigest ?? "none"} new={source.Digest} main={main}";
                if (firstFailure is not null) details.Add("script-reason=" + script.Reason);
                if (script.Detail is not null) details.Add(script.Detail);
                if (script.Backup is not null) recovery = " backup=" + JsonSerializer.Serialize(script.Backup);
            }
            else
            {
                var keepAlive = script.SshdKeepAlive!;
                var keepAliveReason = keepAlive.Reason is null ? "" : " sshd_keepalive_reason=" + keepAlive.Reason;
                scriptFields = $" old={script.Previous ?? "none"} new={script.Readback} main={main} backup={script.Backup} sshd_keepalive={keepAlive.Outcome}{keepAliveReason}";
            }
        }

        if (listFailure is not null)
        {
            var evidence = diagnostics.ListEvidence is { } command ? " " + command.Format() : "";
            details.Add("diagnostic-list=" + listFailure + evidence);
        }
        else if (diagnostics.RecoveredElapsedMs is long elapsedMs)
            details.Add($"diagnostic-list=timed-out-then-ok elapsed_ms={elapsedMs}");
        foreach (var failure in failures.Skip(1))
            details.Add($"diagnostic-tool={failure.Pin.PackageId} {failure.Reason}");
        var detail = details.Count == 0 ? "" : " detail=" + JsonSerializer.Serialize(string.Join("; ", details));
        var changed = changes.Count == 0 ? "none" : string.Join(',', changes);
        Append($"EXECUTOR_TOOLS_DEPLOY executor={executor} {outcome}{scriptFields}{detail}{recovery} diagnostic_tools={changed}");
    }

    private void Append(string detail) => writer.AppendRequired("executor-tools-deploy", null, detail,
        clock.GetUtcNow(), $"executor-tools-deploy:{Guid.NewGuid():N}");
}

using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record OrchestratorBuildCheckRequest(
    string WorktreeRoot,
    IReadOnlyList<string> Projects,
    TimeSpan Timeout,
    IReadOnlyList<string>? BuildTargets = null);

public sealed record OrchestratorBuildCheckResult(
    bool Ran,
    int ExitCode,
    string Output);

internal interface ICompletionBuildBudgetSource
{
    WorkerBuildBudgetSizing.Result ResolveBudget(string worktreeRoot, IReadOnlyList<string> projects);
}

internal sealed record OrchestratorBuildEvidenceResolution(
    bool MissingEvidence,
    bool BuildFailed,
    string Diagnostic,
    CompletionBuildEvidenceOperation? Operation = null)
{
    internal WorkerBuildApplicabilityExplanation? Applicability { get; init; }
    public bool Pending => Operation?.IsPending == true;
    public bool FailsRound => MissingEvidence || BuildFailed;

    public string AppendDiagnostic(string? standardError)
    {
        var combined = Append(standardError, Diagnostic);
        if (BuildFailed)
        {
            combined = Append(
                combined,
                DispatchFailureDiagnosticMarker.Format(DispatchFailureDiagnosticMarker.WorkerBuildCheckFailed));
        }

        if (MissingEvidence)
        {
            combined = Append(
                combined,
                DispatchFailureDiagnosticMarker.Format(DispatchFailureDiagnosticMarker.WorkerBuildEvidenceMissing));
        }

        // Keep this block adjacent to the final host marker so failure-detail extraction
        // cannot mistake preceding worker-authored reasons for the host explanation.
        if (Applicability is not null)
            combined = Append(combined, WorkerBuildApplicabilityFormatter.Format(Applicability));

        return combined;
    }

    private static string Append(string? current, string? next) =>
        string.IsNullOrWhiteSpace(next)
            ? current ?? string.Empty
            : string.IsNullOrEmpty(current)
                ? next
                : current.TrimEnd() + Environment.NewLine + next;
}

public static class OrchestratorBuildEvidenceCheck
{
    internal const string BusyChannelClaim = "worker_build_channel_busy";
    internal const string UnverifiedBusyChannel = "worker_build_channel_evidence=unverified-busy-claim";

    // Aggregate worker output can request an evidence hold, never establish child provenance
    // or authorize a build. Keep the actual invocation verdict ahead of this diagnostic.
    internal static OrchestratorBuildEvidenceResolution RetainUnverifiedBusyClaim(
        OrchestratorBuildEvidenceResolution resolution, string workerOutput) =>
        resolution.MissingEvidence && !resolution.BuildFailed &&
        workerOutput.Contains(BusyChannelClaim, StringComparison.Ordinal)
            ? resolution with { Diagnostic = resolution.Diagnostic + Environment.NewLine + UnverifiedBusyChannel +
                "; authoritative host-captured generated-client terminal result bound to dispatch, channel and completion is required; no busy recovery authorized" }
            : resolution;

    internal const string ScriptRelativePath = "scripts/Invoke-WorkerBuildCheck.ps1";
    // Published by the App's OrchestratorHome accessor before command dispatch.
    internal const string HomeEnvironmentVariable = "MCG_ORCHESTRATOR_HOME";
    // A full 10-project rebuild takes about 9 to 10 minutes under acceptance-gate load.
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(12);

    internal static OrchestratorBuildEvidenceResolution Resolve(
        string worktreeRoot,
        AgentRole role,
        IEnumerable<string> changedPaths,
        IEnumerable<string> dirtyPaths,
        bool failedWorkerBuildCheck,
        Func<WorkerBuildReceiptVerdict> workerBuildReceipt,
        Func<OrchestratorBuildCheckRequest, OrchestratorBuildCheckResult> runBuildCheck,
        Func<OrchestratorBuildCheckRequest, CompletionBuildEvidenceOperation>? reconcileOperation = null,
        bool hasOperation = false,
        string? expectedScopeMetadataDigest = null,
        WorkerBuildProjectScope.DispatchContext? completedDispatch = null,
        DotnetBuildTargetSelection? selection = null,
        Func<IReadOnlyList<string>, WorkerBuildBudgetSizing.Result>? budgetResolver = null)
    {
        if (failedWorkerBuildCheck)
        {
            return new(MissingEvidence: false, BuildFailed: false, Diagnostic: string.Empty);
        }

        if (selection?.Error is { } error)
            return new(true, false, "worker_build_target_selection=error; " + error);

        IReadOnlyList<string> projects = WorkerBuildEvidenceRequirement.FindRequiredProjects(
            worktreeRoot,
            role,
            changedPaths,
            dirtyPaths);
        if (role is AgentRole.Developer or AgentRole.Tester &&
            (completedDispatch?.Dispatch.WorkerBuildScope is not null || expectedScopeMetadataDigest is not null || File.Exists(WorkerBuildProjectScope.MetadataPath(worktreeRoot))))
        {
            try
            {
                projects = (completedDispatch is null
                    ? WorkerBuildProjectScope.Resolve(worktreeRoot, projects, changedPaths.Concat(dirtyPaths), expectedScopeMetadataDigest)
                    : completedDispatch.Resolve(worktreeRoot, projects, changedPaths.Concat(dirtyPaths))).Projects;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or CompletionBuildScanDeadlineException))
            {
                return new(true, false, $"worker_build_scope=invalid; {exception.Message}");
            }
        }
        var targets = selection?.WithRequiredProjects(projects);
        if (selection is not null)
            projects = projects.Concat(selection.Projects).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selection?.AbsenceProof is { } proof && targets?.Count == 0)
            return new(false, false, "worker_build_target_selection=NotApplicable; " + proof);
        if (projects.Count == 0 && targets is not { Count: > 0 } && !hasOperation)
        {
            return new(MissingEvidence: false, BuildFailed: false, Diagnostic: string.Empty);
        }
        var receipt = workerBuildReceipt();
        var missingProjects = receipt.Matches
            ? WorkerBuildReceiptCoverage.FindMissingProjects(projects, receipt.Projects)
            : [];
        if (receipt.Matches && missingProjects.Count == 0 && !hasOperation && selection is null)
        {
            return new(MissingEvidence: false, BuildFailed: false, Diagnostic: string.Empty);
        }

        var receiptReason = receipt.Matches
            ? $"projects-incomplete; missing_projects={string.Join(", ", missingProjects)}"
            : receipt.Reason;
        if (!receipt.Matches && !string.IsNullOrWhiteSpace(receipt.Detail))
            receiptReason += $"; digest_detail={receipt.Detail}";
        if (reconcileOperation is null && selection is not null)
            return new(true, false, "worker_build_target_selection=available; completion build coordinator is unavailable.");

        var budget = ResolveBudget(projects, budgetResolver);
        if (reconcileOperation is not null)
        {
            var operation = reconcileOperation(new(worktreeRoot, projects, budget.Budget, targets));
            if (operation.IsPending)
                return new(false, false, AppendPendingBudgetDiagnostic(operation.Diagnostic, budget), operation);
            var finalReceipt = workerBuildReceipt();
            var covered = finalReceipt.Matches &&
                WorkerBuildReceiptCoverage.FindMissingProjects(projects, finalReceipt.Projects).Count == 0;
            var success = operation.Phase == CompletionBuildEvidencePhase.Success && covered;
            return new(
                !success && operation.Phase != CompletionBuildEvidencePhase.CompilerFailure,
                operation.Phase == CompletionBuildEvidencePhase.CompilerFailure,
                $"worker_build_receipt={receiptReason}; build_evidence_producer=orchestrator; " +
                $"build_evidence_operation={operation.Id}; build_evidence_outcome={operation.Phase}; " +
                $"receipt_coverage={covered}; {operation.Diagnostic} {FormatBudgetDiagnostic(budget)}", operation);
        }
        OrchestratorBuildCheckResult result;
        try
        {
            result = runBuildCheck(new(worktreeRoot, projects, budget.Budget));
        }
        catch (Exception exception)
        {
            result = new(false, -1, $"Orchestrator build evidence check could not run: {exception.Message}");
        }

        var projectsDiagnostic = $"projects={string.Join(",", projects)}";
        var boundedOutput = VerificationTextBounds.BoundText(result.Output.Trim(), path: null);
        var budgetDiagnostic = FormatBudgetDiagnostic(budget);
        if (!result.Ran)
        {
            return new(
                MissingEvidence: true,
                BuildFailed: false,
                Diagnostic: $"worker_build_receipt={receiptReason}; build_evidence_attempt=orchestrator; {projectsDiagnostic}; no compile verdict produced. {budgetDiagnostic} {boundedOutput}".Trim());
        }

        return new(
            MissingEvidence: false,
            BuildFailed: result.ExitCode != 0,
            Diagnostic: $"worker_build_receipt={receiptReason}; build_evidence_producer=orchestrator; {projectsDiagnostic}; {budgetDiagnostic} {boundedOutput}".Trim());
    }

    private static string FormatBudgetDiagnostic(WorkerBuildBudgetSizing.Result budget) =>
        $"build_budget={budget.Budget:c}; budget_derivation={budget.Derivation}";

    internal static string AppendPendingBudgetDiagnostic(string? existingDiagnostic, WorkerBuildBudgetSizing.Result budget)
    {
        var diagnostic = FormatBudgetDiagnostic(budget);
        if (string.IsNullOrWhiteSpace(existingDiagnostic))
            return diagnostic;

        return existingDiagnostic.Contains(diagnostic, StringComparison.Ordinal)
            ? existingDiagnostic
            : $"{existingDiagnostic} {diagnostic}";
    }

    internal static WorkerBuildBudgetSizing.Result ResolveBudget(
        IReadOnlyList<string> projects, Func<IReadOnlyList<string>, WorkerBuildBudgetSizing.Result>? budgetResolver)
    {
        var budget = budgetResolver?.Invoke(projects)
            ?? WorkerBuildBudgetSizing.Size(projects, [], DefaultTimeout, WorkerBuildBudgetSizing.Ceiling);
        return budget.Budget < DefaultTimeout ? budget with { Budget = DefaultTimeout } : budget;
    }

    public static string? ResolveScriptPath(Func<string, string?>? readEnvironment = null)
    {
        var home = (readEnvironment ?? Environment.GetEnvironmentVariable)(HomeEnvironmentVariable)?.Trim();
        return string.IsNullOrEmpty(home)
            ? null
            : Path.GetFullPath(Path.Combine(home, ScriptRelativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    public static string FormatScriptInvocation(string? scriptPath) =>
        scriptPath is null
            ? $"[Invoke-WorkerBuildCheck.ps1 unavailable: orchestrator home unresolved ({HomeEnvironmentVariable} unset)]"
            : $"& '{EscapeSingleQuoted(scriptPath)}'";

    public static string BuildCommand(IReadOnlyList<string> projects) =>
        BuildCommand(ResolveScriptPath(), projects);

    internal static string BuildCommand(string? scriptPath, IReadOnlyList<string> projects)
    {
        var arguments = string.Join(" ", projects.Select(project => $"'{EscapeSingleQuoted(project)}'"));
        return $"{FormatScriptInvocation(scriptPath)} {arguments}".TrimEnd();
    }

    public static OrchestratorBuildCheckResult RunDefault(OrchestratorBuildCheckRequest request) =>
        Run(request, Environment.GetEnvironmentVariable,
            launchRequest => Task.Run(() => WorkerProcessRunner.RunBufferedAsync(launchRequest, CancellationToken.None))
                .GetAwaiter().GetResult());

    internal static OrchestratorBuildCheckResult Run(
        OrchestratorBuildCheckRequest request,
        Func<string, string?> readEnvironment,
        Func<WorkerProcessRunRequest, WorkerProcessRunResult> launch)
    {
        var scriptPath = ResolveScriptPath(readEnvironment);
        if (scriptPath is null)
        {
            return new(false, -1, $"Build evidence script not found: orchestrator home unresolved ({HomeEnvironmentVariable} unset)");
        }

        if (!File.Exists(scriptPath))
        {
            return new(false, -1, $"Build evidence script not found: {scriptPath}");
        }

        try
        {
            var result = launch(new WorkerProcessRunRequest(
                BuildCommand(scriptPath, request.Projects),
                request.WorktreeRoot,
                Timeout: request.Timeout));
            return ClassifyOutput(result.ExitCode, CombineOutput(result.StandardOutput, result.StandardError));
        }
        catch (OperationCanceledException)
        {
            return new(false, -1, $"Build evidence check timed out after {request.Timeout}.");
        }
        catch (Exception exception)
        {
            return new(false, -1, $"Build evidence check failed to launch: {exception.Message}");
        }
    }

    internal static OrchestratorBuildCheckResult ClassifyOutput(int exitCode, string output)
    {
        if (exitCode == 0)
        {
            return output.Contains("PASS build: 0 errors", StringComparison.OrdinalIgnoreCase)
                ? new(true, 0, output)
                : new(false, exitCode, $"Build evidence check returned malformed success output. {output}".Trim());
        }

        if (output.Contains("build-check apparatus failure:", StringComparison.Ordinal) &&
            !output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Any(WorkerBuildLogErrorReader.IsCompilerDiagnostic))
            return new(false, exitCode, $"Build evidence check hit an apparatus failure; no compiler verdict. {output}".Trim());

        var isMissingProject = output.Contains("FAIL build: missing project(s)", StringComparison.OrdinalIgnoreCase);
        var hasFailureVerdict = output.Contains(": error ", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("FAIL build:", StringComparison.OrdinalIgnoreCase);
        return !isMissingProject && hasFailureVerdict
            ? new(true, exitCode, output)
            : new(false, exitCode, $"Build evidence check returned no compiler verdict. {output}".Trim());
    }

    private static string EscapeSingleQuoted(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string CombineOutput(string standardOutput, string standardError) =>
        $"{standardOutput}{Environment.NewLine}{standardError}".Trim();
}

using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// The default focused evidence resolver already accepts semicolon-separated targets and
// combines compatible filters by resolved project. Each member retains its own proof identity.
internal sealed record SoloRepairCheckBatch(string GoalId, IReadOnlyList<SoloRepairCheckBatch.Member> Members)
{
    internal sealed record Member(SoloRepairCheckRequest Request, string Project, IReadOnlyList<string> Targets)
    {
        internal bool CanRunInBatch(string checkout)
        {
            try
            {
                // Exact project targets skip project expansion and use the planner's filter validation.
                return Targets.All(target => FocusedEvidenceRequestResolver.TryNormalizeFocusedEvidenceFilter(
                    target[(Project.Length + 1)..], allowMappedProject: true, checkout, Project, out _, out _, out _));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    [JsonIgnore]
    public string Key => SoloBaselineRepairStore.Key(
        ["solo-repair-batch", GoalId, .. Members.SelectMany(member => new[] { member.Request.Key, member.Request.ProofIdentity })]);

    [JsonIgnore]
    public string CombinedRequest => string.Join("; ", Members.SelectMany(member => member.Targets).Distinct(StringComparer.Ordinal));

    internal static IEnumerable<SoloRepairCheckBatch> Plan(string goalId, IEnumerable<SoloRepairCheckRequest> requests,
        Func<string, AcceptanceGateEngineSettings?> readSettings)
    {
        foreach (var checkout in requests.GroupBy(request => request.CheckoutSha))
        {
            if (checkout.Count() < 2) continue;
            var settings = readSettings(checkout.Key);
            if (settings is null || GoPackageFocusedEvidence.Applies(settings) ||
                CrosswalkFocusedEvidence.Applies(settings) || RustNextestFocusedEvidence.Applies(settings)) continue;

            foreach (var project in checkout.Select(request => ResolveMember(request with { GoalId = goalId }, settings))
                         .Where(item => item.HasValue).Select(item => item.GetValueOrDefault())
                         .GroupBy(item => item.Project, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var mode in project.Select(item => item.Member).GroupBy(member =>
                             (member.Request.BaselineSha, member.Request.RunBaseline, member.Request.AllowCandidatePass)))
                {
                    var members = mode.OrderBy(member => member.Request.Key, StringComparer.Ordinal).ToArray();
                    if (members.Length > 1) yield return new(goalId, members);
                }
            }
        }
    }

    internal static AcceptanceGateEngineSettings? ReadSettings(OrchestratorWorkspace workspace, string checkoutSha)
    {
        var root = workspace.ExecutionDirectory;
        var home = workspace.ProjectHomeDirectoryOrNull;
        try
        {
            // The focused owner prefers a project-home manifest, then the exact checkout's manifest.
            if (home is not null && File.Exists(AcceptanceManifestLocator.SearchedLocations(root, home)[0]))
                return AcceptanceGateEngineSettings.Load(root, home);

            foreach (var manifest in AcceptanceManifestLocator.SearchedLocations(root))
            {
                var relative = Path.GetRelativePath(root, manifest).Replace('\\', '/');
                var read = GitCli.RunWithRawUtf8Output(root, "show", $"{checkoutSha}:{relative}");
                if (read.DrainTimedOut) return null;
                if (read.Succeeded) return AcceptanceGateEngineSettings.Parse(read.Output);
            }

            return new AcceptanceGateEngineSettings();
        }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
        {
            return null;
        }
    }

    private static (string Project, Member Member)? ResolveMember(SoloRepairCheckRequest request,
        AcceptanceGateEngineSettings settings)
    {
        var finding = SoloAcceptanceFailureReceiptReader.BindRetainedRepairRequest(request.Finding);
        if (finding.Request is not { } selection || finding.Project is not { } retainedProject ||
            !FocusedEvidenceProjectResolver.TryResolve(retainedProject, settings, out var project) ||
            !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return null;

        var items = selection.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0) return null;
        var targets = new List<string>(items.Length);
        foreach (var item in items)
        {
            var separator = item.IndexOf(':');
            var resolved = AcceptancePolicyShardPlanner.InfrastructureTestsProject;
            if (separator >= 0 && !FocusedEvidenceProjectResolver.TryResolve(item[..separator].Trim(), settings, out resolved))
                return null;
            var expression = item[(separator + 1)..].TrimStart();
            if (expression.Length == 0 || !string.Equals(project, resolved, StringComparison.OrdinalIgnoreCase)) return null;

            // Exact project paths keep Infrastructure aliases from expanding into extracted projects.
            targets.Add($"{project}: {expression}");
        }

        return (project, new Member(request, project, targets));
    }
}

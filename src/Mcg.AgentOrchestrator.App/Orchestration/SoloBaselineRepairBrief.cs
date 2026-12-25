using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloBaselineRepairBrief
{
    internal static string Build(string identity, string check, string baseline, string? request,
        string? attempt, IReadOnlyList<SoloAcceptanceArtifact>? baselineArtifacts)
    {
        var reproduction = !string.IsNullOrWhiteSpace(attempt) && baselineArtifacts is { Count: > 0 }
            ? $"Use the conductor's attribution attempt {attempt} on main revision {baseline} (the merge base) as reproduction evidence for {identity}. " +
              $"Baseline artifacts: {string.Join("; ", baselineArtifacts.Select(artifact => $"{artifact.Path} (SHA-256 {artifact.Sha256})"))}. " +
              $"The Developer confirms that the cited receipt matches the failing identity {identity}."
            : $"No receipt artifacts were recorded for {identity} on revision {baseline}. " +
              $"The Developer attaches reproduction output from request {request}.";

        return $"Repair baseline test failure {identity} in {check} on revision {baseline}. " +
            $"Reproduce using {request} and make the original exact case pass on the integration branch.\n\n" +
            "## Acceptance criteria\n" +
            $"1. {reproduction} Developer owns; Acceptance executes.\n" +
            $"2. The original exact case {identity} passes on the integration branch. Developer owns; Acceptance executes.\n" +
            $"3. Preserve the original assertions of {identity} unless the brief states a deliberate contract change. Reviewer owns; Reviewer executes.\n" +
            $"4. The Developer reports the reproduction and post-fix results for {identity}. Developer owns; Acceptance executes.";
    }
}

using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloBaselineRepairBrief
{
    internal static string Build(string identity, string check, string baseline, string? request,
        string? attempt, IReadOnlyList<SoloAcceptanceArtifact>? baselineArtifacts,
        IReadOnlyList<string>? coFailingIdentities = null,
        IReadOnlyList<SoloRepairSuspectLanding>? suspectLandings = null,
        IReadOnlyList<string>? failingTestFiles = null)
    {
        var reproduction = !string.IsNullOrWhiteSpace(attempt) && baselineArtifacts is { Count: > 0 }
            ? $"Use the conductor's attribution attempt {attempt} on main revision {baseline} (the merge base) as reproduction evidence for {identity}. " +
              $"Baseline artifacts: {string.Join("; ", baselineArtifacts.Select(artifact => $"{artifact.Path} (SHA-256 {artifact.Sha256})"))}. " +
              $"The Developer confirms that the cited receipt matches the failing identity {identity}."
            : $"No receipt artifacts were recorded for {identity} on revision {baseline}. " +
              $"The Developer attaches reproduction output from request {request}.";

        var others = (coFailingIdentities ?? []).Where(name => name != identity)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var identities = others.Length == 0 ? identity
            : string.Join(", ", others.SkipLast(1).Prepend(identity)) + " and " + others[^1];
        var failure = others.Length == 0 ? "failure" : "failures";
        var cases = others.Length == 0 ? "case" : "cases";
        var verb = others.Length == 0 ? "passes" : "pass";

        var brief = $"Repair baseline test {failure} {identities} in {check} on revision {baseline}. " +
            $"Reproduce using {request} and make the original exact {cases} pass on the integration branch.\n\n" +
            "## Acceptance criteria\n" +
            $"1. {reproduction} Developer owns; Acceptance executes.\n" +
            $"2. The original exact {cases} {identities} {verb} on the integration branch. Developer owns; Acceptance executes.\n" +
            $"3. Preserve the original assertions of {identity} unless the brief states a deliberate contract change. Reviewer owns; Reviewer executes.\n" +
            $"4. The Developer reports the reproduction and post-fix results for {identities}. Developer owns; Acceptance executes.";

        if (suspectLandings is { Count: > 0 })
        {
            brief += "\n\n## Suspect landings\n" +
                "These landings on main touched code the failing tests exercise; for each landing, " +
                "the Developer and Reviewer decide whether the test or the shipped code should change.\n" +
                string.Join("\n", suspectLandings.Select(landing =>
                    $"- {landing.Revision[..Math.Min(12, landing.Revision.Length)]} {landing.Subject.ReplaceLineEndings(" ")}"));
        }

        var paths = (failingTestFiles ?? []).Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0) return brief;
        return brief + "\n\n## Scope\n" +
            string.Join("\n", paths.Select(path => $"- `{path}`")) +
            "\nThe Developer edits only those files and the code they exercise.";
    }
}

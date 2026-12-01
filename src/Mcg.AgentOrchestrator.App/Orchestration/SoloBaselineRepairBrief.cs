namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloBaselineRepairBrief
{
    internal static string Build(string identity, string check, string baseline, string? request) =>
        $"Repair baseline test failure {identity} in {check} on revision {baseline}. " +
        $"Reproduce using {request} and make the original exact case pass on the integration branch.\n\n" +
        "## Acceptance criteria\n" +
        $"1. Reproduce the failure of {identity} using {request} on revision {baseline} before changing code. Developer owns; Reviewer executes.\n" +
        $"2. The original exact case {identity} passes on the integration branch. Developer owns; Acceptance executes.\n" +
        $"3. Preserve the original assertions of {identity} unless the brief states a deliberate contract change. Reviewer owns; Reviewer executes.\n" +
        $"4. The Developer reports the reproduction and post-fix results for {identity}. Developer owns; Acceptance executes.";
}

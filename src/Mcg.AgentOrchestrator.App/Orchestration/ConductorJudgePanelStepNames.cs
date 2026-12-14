namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorJudgePanelStepNames
{
    internal const string Enrolment = "enrolment";
    internal const string Housekeeping = "housekeeping";
    internal const string SourceRead = "source-read";
    internal const string CursorCommit = "cursor-commit";

    internal static readonly IReadOnlyList<string> All = Array.AsReadOnly(new[]
    {
        Enrolment, Housekeeping, SourceRead, CursorCommit
    });
}

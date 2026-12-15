namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorBriefDraftScopeGapCheck
{
    private const string Name = "scope-coverage";

    internal static AuthorBriefDraftCheck Run(string markdown, string mainHead, IAuthorBriefDraftRepository repository)
    {
        IReadOnlyList<BriefGap> gaps;
        try
        {
            gaps = BriefGapCheck.Run(markdown, mainHead, new Repository(mainHead, repository));
        }
        catch (InvalidOperationException exception)
        {
            return new(Name, false, $"Validation could not be completed at {mainHead}: {exception.Message}");
        }

        var paths = gaps.Where(gap => gap.Kind == BriefGapKind.OutOfScopePath)
            .Select(gap => $"`{gap.Subject}`")
            .ToArray();
        if (paths.Length == 0)
            return new(Name, true, "No out-of-scope path gaps found.");

        return new(Name, false, $"Paths outside every Scope entry: {string.Join(", ", paths)}. " +
            "Move exemplar-only references to Measured premise, add paths to Scope, or mark new paths as new and cover them with a Scope entry marked new.");
    }

    private sealed class Repository(string mainHead, IAuthorBriefDraftRepository inner) : IBriefGapRepository
    {
        public string ResolveBaseRevision() => mainHead;

        public BriefPathKind GetPathKind(string revision, string path)
        {
            if (inner.TrackedLineCount(revision, path) is not null)
                return BriefPathKind.File;

            return inner.IsTrackedDirectory(revision, path) ? BriefPathKind.Directory : BriefPathKind.Missing;
        }

        public int? TrackedLineCount(string revision, string path) => inner.TrackedLineCount(revision, path);
    }
}

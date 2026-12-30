namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum CommitAncestryOutcome
{
    Ancestor,
    NotAncestor,
    Failed
}

internal sealed record CommitAncestryResult(CommitAncestryOutcome Outcome, GitCli.GitResult? FailedCommand = null);

internal static class CommitAncestryReader
{
    internal static CommitAncestryResult IsAncestor(string directory, string ancestor, string descendant,
        Func<string, string[], GitCli.GitResult>? runner = null)
    {
        var answer = CommitPairReadMemo.Shared.IsAncestor(directory, ancestor, descendant, runner);
        if (answer.UncacheableCommand is { } failure)
            return new(CommitAncestryOutcome.Failed, failure);

        return new(answer.Value ? CommitAncestryOutcome.Ancestor : CommitAncestryOutcome.NotAncestor);
    }
}

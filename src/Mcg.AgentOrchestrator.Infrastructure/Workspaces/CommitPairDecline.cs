namespace Mcg.AgentOrchestrator.Infrastructure;

internal enum CommitPairDecline
{
    RevisionNotCommit, UnreadableTree, Gitlink, Symlink, NewlineQuoting,
    UnsupportedPathEncoding, RenameDetectionRequired
}

internal static class InProcessGitRepositoryStateCauses
{
    internal const string AttributesFile = "attributes-file";
    internal const string BinaryShowBlob = "binary-show-blob";
    internal const string CaseCollidingTreePaths = "case-colliding-tree-paths";
    internal const string CommitArguments = "commit-arguments";
    internal const string CommitBreakDetection = "commit-break-detection";
    internal const string CommitInProgress = "commit-in-progress";
    internal const string CommitRenameDetection = "commit-rename-detection";
    internal const string DirtyOrUnreadableWorkingTree = "dirty-or-unreadable-working-tree";
    internal const string DuplicateConfigKey = "duplicate-config-key";
    internal const string EmptyCommitMessage = "empty-commit-message";
    internal const string Grafts = "grafts";
    internal const string HeadNotBranch = "head-not-branch";
    internal const string HookFiles = "hook-files";
    internal const string InvalidLinkedWorktreePointers = "invalid-linked-worktree-pointers";
    internal const string InvalidWorktreeBranch = "invalid-worktree-branch";
    internal const string LinkedWorktreeCaller = "linked-worktree-caller";
    internal const string LockedWorktreeRegistration = "locked-worktree-registration";
    internal const string MissingLinkedWorktreeBranch = "missing-linked-worktree-branch";
    internal const string MissingRegisteredWorktree = "missing-registered-worktree";
    internal const string MissingRepositoryDirectories = "missing-repository-directories";
    internal const string NestedWorktreeTarget = "nested-worktree-target";
    internal const string NothingToCommit = "nothing-to-commit";
    internal const string ObjectAlternates = "object-alternates";
    internal const string OccupiedWorktreeTarget = "occupied-worktree-target";
    internal const string PackedObjects = "packed-objects";
    internal const string PackedRefs = "packed-refs";
    internal const string PlannerIoError = "planner-io-error";
    internal const string RegisteredLinkedWorktrees = "registered-linked-worktrees";
    internal const string ReplacementRefs = "replacement-refs";
    internal const string ShallowRepository = "shallow-repository";
    internal const string ShowArguments = "show-arguments";
    internal const string ShowBlobTooLarge = "show-blob-too-large";
    internal const string ShowDiagnosticTooLong = "show-diagnostic-too-long";
    internal const string SparseCheckout = "sparse-checkout";
    internal const string UnreadableHead = "unreadable-head";
    internal const string UnreadableIndex = "unreadable-index";
    internal const string UnreadableShowBlob = "unreadable-show-blob";
    internal const string UnreadableShowCommit = "unreadable-show-commit";
    internal const string UnreadableShowTree = "unreadable-show-tree";
    internal const string UnregisteredWorktreeTarget = "unregistered-worktree-target";
    internal const string UnresolvedWorktreeStart = "unresolved-worktree-start";
    internal const string UnsafeMetadata = "unsafe-metadata";
    internal const string UnsafeWorktreeDeletion = "unsafe-worktree-deletion";
    internal const string UnsafeWorktreeRegistration = "unsafe-worktree-registration";
    internal const string UnsafeWorktreeTarget = "unsafe-worktree-target";
    internal const string UnsupportedCommitLineDiff = "unsupported-commit-line-diff";
    internal const string UnsupportedCommitPathspec = "unsupported-commit-pathspec";
    internal const string UnsupportedConfigSection = "unsupported-config-section";
    internal const string UnsupportedConfigSemantics = "unsupported-config-semantics";
    internal const string UnsupportedConfigSyntax = "unsupported-config-syntax";
    internal const string UnsupportedConfigValue = "unsupported-config-value";
    internal const string UnsupportedHooksPath = "unsupported-hooks-path";
    internal const string UnsupportedHost = "unsupported-host";
    internal const string UnsupportedIdentity = "unsupported-identity";
    internal const string UnsupportedShowCommitDate = "unsupported-show-commit-date";
    internal const string UnsupportedTreePath = "unsupported-tree-path";
    internal const string UnsupportedWorktreeCommitMessage = "unsupported-worktree-commit-message";
    internal const string UnsupportedWorktreeLockReason = "unsupported-worktree-lock-reason";
    internal const string WorktreeArguments = "worktree-arguments";
    internal const string WorktreeBranchCheckedOut = "worktree-branch-checked-out";
    internal const string WorktreeBranchExists = "worktree-branch-exists";
    internal const string WorktreeConfig = "worktree-config";
    internal const string WorktreeLocalObjects = "worktree-local-objects";
    internal const string WorktreeLocalRefs = "worktree-local-refs";
    internal const string WorktreeRegistrationExists = "worktree-registration-exists";

    internal static IReadOnlySet<string> Unserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        AttributesFile,
        BinaryShowBlob,
        CaseCollidingTreePaths,
        CommitArguments,
        CommitBreakDetection,
        CommitInProgress,
        CommitRenameDetection,
        DirtyOrUnreadableWorkingTree,
        DuplicateConfigKey,
        EmptyCommitMessage,
        Grafts,
        HeadNotBranch,
        HookFiles,
        InvalidLinkedWorktreePointers,
        InvalidWorktreeBranch,
        LinkedWorktreeCaller,
        LockedWorktreeRegistration,
        MissingLinkedWorktreeBranch,
        MissingRegisteredWorktree,
        MissingRepositoryDirectories,
        NestedWorktreeTarget,
        NothingToCommit,
        ObjectAlternates,
        OccupiedWorktreeTarget,
        PackedObjects,
        PackedRefs,
        PlannerIoError,
        RegisteredLinkedWorktrees,
        ReplacementRefs,
        ShallowRepository,
        ShowArguments,
        ShowBlobTooLarge,
        ShowDiagnosticTooLong,
        SparseCheckout,
        UnreadableHead,
        UnreadableIndex,
        UnreadableShowBlob,
        UnreadableShowCommit,
        UnreadableShowTree,
        UnregisteredWorktreeTarget,
        UnresolvedWorktreeStart,
        UnsafeMetadata,
        UnsafeWorktreeDeletion,
        UnsafeWorktreeRegistration,
        UnsafeWorktreeTarget,
        UnsupportedCommitLineDiff,
        UnsupportedCommitPathspec,
        UnsupportedConfigSection,
        UnsupportedConfigSemantics,
        UnsupportedConfigSyntax,
        UnsupportedConfigValue,
        UnsupportedHooksPath,
        UnsupportedHost,
        UnsupportedIdentity,
        UnsupportedShowCommitDate,
        UnsupportedTreePath,
        UnsupportedWorktreeCommitMessage,
        UnsupportedWorktreeLockReason,
        WorktreeArguments,
        WorktreeBranchCheckedOut,
        WorktreeBranchExists,
        WorktreeConfig,
        WorktreeLocalObjects,
        WorktreeLocalRefs,
        WorktreeRegistrationExists,
    };
}

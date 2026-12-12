internal static class InProcessGitWorktreeDoubleForceForms
{
    internal static bool Matches(IReadOnlyList<string> args) =>
        args is ["worktree", "remove", "--force", "--force", _];

    // The existing planner proves the target clean and unlocked. In that state
    // both force levels remove the same checkout and registration.
    internal static string[] Normalize(IReadOnlyList<string> args) =>
        ["worktree", "remove", "--force", args[^1]];
}

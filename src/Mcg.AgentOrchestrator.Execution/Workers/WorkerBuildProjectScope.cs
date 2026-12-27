using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>Selection inputs, never build evidence. One invocation must build the entire returned scope.</summary>
public static class WorkerBuildProjectScope
{
    public const string MetadataRelativePath = ".orchestrator-context/worker-build-scope.json";
    public sealed record Metadata(int Version, string WorktreeRoot, string GitCommonDirectory,
        string Branch, string GoalId, string TaskId, string DispatchIdentity,
        string GoalBaseline, string DispatchBase, string IntegrationBranch);
    public sealed record Result(IReadOnlyList<string> RequestedProjects, IReadOnlyList<string> RequiredProjects,
        IReadOnlyList<string> Projects, string Identity, string MetadataDigest, string StableMetadataDigest);
    internal sealed record DispatchContext(GoalId GoalId, TaskId TaskId, TaskDispatchRecord Dispatch)
    {
        internal Result Resolve(string root, IEnumerable<string> projects, IEnumerable<string>? paths = null) =>
            ResolveForDispatch(root, projects, GoalId, TaskId, Dispatch, paths);
    }

    public static string MetadataPath(string root) => Path.Combine(root, MetadataRelativePath);

    // The configured integration relationship is resolved once and then preserved across correction rounds.
    public static void Prepare(string root, string goalId, string taskId, string integrationBranch, string? pinnedGoalBaseline = null,
        Action<string>? diagnostic = null)
    {
        root = Canonical(root);
        var repository = WorkerBuildRepositoryFacts.ReadIdentity(root);
        var branch = repository.RequireBranch();
        var head = repository.Head;
        var common = Canonical(repository.CommonDirectory);
        var path = MetadataPath(root);
        ValidatePath(root, path, mustExist: false);
        Metadata? previous = File.Exists(path) ? ReadMetadata(root) : null;
        if (previous is not null)
        {
            var squashed = DispatchBaseSquashedOff(root, common, head, previous);
            // Retain every metadata guard, replacing only the confirmed stale dispatch ancestry.
            ValidateMetadata(root, branch, common, head, squashed ? previous with { DispatchBase = head } : previous);
            // Older worktrees initialized by the explicit operator bridge only know the branch prefix.
            // A tracked dispatch can bind that same root/branch/baseline to its full goal identity once.
            var sameGoal = previous.GoalId == goalId ||
                (previous.TaskId == "legacy-operator" && branch.StartsWith("goal/", StringComparison.OrdinalIgnoreCase) &&
                    previous.GoalId == branch["goal/".Length..] && goalId.StartsWith(previous.GoalId, StringComparison.Ordinal));
            if (!sameGoal || previous.IntegrationBranch != integrationBranch)
                throw new IOException("Worker build scope goal/integration identity changed; conductor must replace the scope explicitly.");
            if (pinnedGoalBaseline is not null && previous.GoalBaseline != pinnedGoalBaseline)
                throw new IOException("Worker build scope baseline differs from the conductor's pinned goal identity.");
            if (squashed)
                (diagnostic ?? Console.Error.WriteLine)($"Worker build scope dispatch base {previous.DispatchBase} is no longer an ancestor of HEAD {head}; replacing the scope.");
        }
        var baseline = pinnedGoalBaseline ?? previous?.GoalBaseline ?? ReadGoalBaseline(root, head, integrationBranch);
        var metadata = new Metadata(1, root, common, branch, goalId, taskId, Guid.NewGuid().ToString("N"),
            baseline, head, integrationBranch);
        ValidateMetadata(root, branch, common, head, metadata);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(metadata), new UTF8Encoding(false));

        static string ReadGoalBaseline(string root, string head, string integrationBranch)
        {
            var branch = TrunkBranchName.Validate(integrationBranch);
            var answer = CommitPairReadMemo.Shared.MergeBase(root, head, $"refs/heads/{branch}",
                static (directory, args) => GitCli.RunForRepository(directory, args));
            if (answer.UncacheableCommand is { } result)
                throw new IOException($"Worker build scope Git merge-base failed (exit={result.ExitCode}): {result.Error.Trim()}");
            return answer.Value;
        }

        static bool DispatchBaseSquashedOff(string root, string common, string head, Metadata previous)
        {
            foreach (var revision in new[] { previous.GoalBaseline, previous.DispatchBase })
                if (revision is null || revision.Length is not (40 or 64) || !revision.All(Uri.IsHexDigit))
                    return false;

            var baseline = GitAncestryMemo.Shared.IsAncestor(common, previous.GoalBaseline, head, root);
            if (!baseline.Succeeded || baseline.DrainTimedOut) return false;
            var dispatch = GitAncestryMemo.Shared.IsAncestor(common, previous.DispatchBase, head, root);
            return dispatch.ExitCode == 1 && !dispatch.DrainTimedOut;
        }
    }

    public static WorkerBuildScopeIdentity ReadDispatchIdentity(string root, string? expectedDispatchBase = null)
    {
        ValidatePath(root, MetadataPath(root), mustExist: true);
        var bytes = File.ReadAllBytes(MetadataPath(root));
        var metadata = JsonSerializer.Deserialize<Metadata>(bytes) ?? throw new IOException("Empty worker build scope metadata.");
        if (expectedDispatchBase is not null && metadata.DispatchBase != expectedDispatchBase)
            throw new IOException("Worker build scope dispatch base changed before worker start.");
        var repository = WorkerBuildRepositoryFacts.ReadIdentity(root);
        ValidateMetadata(Canonical(root), repository.RequireBranch(),
            Canonical(repository.CommonDirectory), repository.Head, metadata);
        return new(metadata.GoalBaseline, Hash(bytes), Convert.ToBase64String(bytes));
    }

    internal static string? PinnedGoalBaseline(Goal goal) => goal.Tasks.SelectMany(task => task.DispatchHistory)
        .Select(dispatch => dispatch.WorkerBuildScope?.GoalBaseline).Where(baseline => baseline is not null)
        .Distinct(StringComparer.Ordinal).SingleOrDefault();

    public static Result Resolve(string root, IEnumerable<string> requestedProjects,
        IEnumerable<string>? additionalPaths = null, string? expectedMetadataDigest = null)
        => ResolveCore(root, requestedProjects, additionalPaths, expectedMetadataDigest, null);

    /// <summary>Validates captured dispatch authority before resolving its historical project scope.</summary>
    public static Result ResolveForDispatch(string root, IEnumerable<string> requestedProjects,
        GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch, IEnumerable<string>? additionalPaths = null)
    {
        var identity = dispatch.WorkerBuildScope;
        if (!SamePath(Canonical(root), Canonical(dispatch.WorkingDirectory)) ||
            (dispatch.GoalId is { } recordedGoal && recordedGoal != goalId))
            throw new IOException("Worker build scope has no matching dispatch owner.");
        if (identity is null)
        {
            if (File.Exists(MetadataPath(root)))
                throw new IOException("Dispatch has no captured worker build scope authority.");
            return Resolve(root, requestedProjects, additionalPaths);
        }
        // Legacy records can only prove their scope while the exact current file is still present.
        if (identity.RetainedMetadataBase64 is null && identity.CapturedDispatchAt is null)
        {
            var current = ReadDispatchIdentity(root, dispatch.BaseCommit);
            if (current.MetadataDigest != identity.MetadataDigest)
                throw new IOException("Worker build scope differs from conductor-captured dispatch identity.");
            var currentBytes = Convert.FromBase64String(current.RetainedMetadataBase64!);
            ValidateDispatchOwner(goalId, taskId, dispatch, identity, currentBytes);
            return ResolveCore(root, requestedProjects, additionalPaths, identity.MetadataDigest, currentBytes);
        }
        var bytes = ReadRetainedDispatchMetadata(root, goalId, taskId, dispatch);
        return ResolveCore(root, requestedProjects, additionalPaths, identity.MetadataDigest, bytes);
    }

    internal static byte[] ReadRetainedDispatchMetadata(string root, GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch)
    {
        var identity = dispatch.WorkerBuildScope ?? throw new IOException("Retained worker build scope authority is missing.");
        if (identity.RetainedMetadataBase64 is null || identity.CapturedDispatchAt is null ||
            identity.CapturedDispatchAt != dispatch.DispatchedAt ||
            !SamePath(Canonical(root), Canonical(dispatch.WorkingDirectory)) ||
            (dispatch.GoalId is { } recordedGoal && recordedGoal != goalId))
            throw new IOException("Retained worker build scope has no matching dispatch authority.");
        var bytes = Convert.FromBase64String(identity.RetainedMetadataBase64);
        if (Hash(bytes) != identity.MetadataDigest)
            throw new IOException("Retained worker build scope contents differ from captured digest.");
        ValidateDispatchOwner(goalId, taskId, dispatch, identity, bytes);
        return bytes;
    }

    private static void ValidateDispatchOwner(GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch,
        WorkerBuildScopeIdentity identity, byte[] bytes)
    {
        var metadata = JsonSerializer.Deserialize<Metadata>(bytes) ?? throw new IOException("Empty retained worker build scope metadata.");
        if (metadata.GoalId != goalId.Value || metadata.TaskId != taskId.Value ||
            metadata.DispatchBase != dispatch.BaseCommit || metadata.GoalBaseline != identity.GoalBaseline)
            throw new IOException("Retained worker build scope differs from authoritative owner or baseline.");
    }

    private static Result ResolveCore(string root, IEnumerable<string> requestedProjects,
        IEnumerable<string>? additionalPaths, string? expectedMetadataDigest, byte[]? retainedBytes)
    {
        root = Canonical(root);
        var repository = WorkerBuildRepositoryFacts.ReadIdentity(root, includeTopLevel: true);
        if (!SamePath(Canonical(repository.TopLevel!), root))
            throw new IOException("Worker build root is not the repository root.");
        var branch = repository.RequireBranch();
        var head = repository.Head;
        var metadataPath = MetadataPath(root);
        var metadataDigest = "none";
        var stableMetadataDigest = "none";
        var baseline = head;
        if (retainedBytes is not null || File.Exists(metadataPath))
        {
            if (retainedBytes is null) ValidatePath(root, metadataPath, mustExist: true);
            var bytes = retainedBytes ?? File.ReadAllBytes(metadataPath);
            metadataDigest = Hash(bytes);
            var metadata = JsonSerializer.Deserialize<Metadata>(bytes) ?? throw new IOException("Empty worker build scope metadata.");
            var common = Canonical(repository.CommonDirectory);
            ValidateMetadata(root, branch, common, head, metadata);
            stableMetadataDigest = WorkerBuildScopeStableDigest.Compute(metadata);
            baseline = metadata.GoalBaseline;
        }
        else if (branch.StartsWith("goal/", StringComparison.OrdinalIgnoreCase) ||
            (File.Exists(Path.Combine(root, ".git")) &&
                root.Replace('\\', '/').Contains("/.orchestrator-worktrees/", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Worker build scope metadata missing for goal worktree. Dispatch must pin the configured integration baseline.");
        if (expectedMetadataDigest is not null && metadataDigest != expectedMetadataDigest)
            throw new IOException("Worker build scope differs from conductor-captured dispatch identity.");

        var paths = WorkerBuildRepositoryFacts.ReadChangedPaths(root, baseline)
            .Concat(additionalPaths ?? []);
        var required = WorkerBuildEvidenceRequirement.ResolveRequiredProjects(root, paths);
        if (required.Errors.Count != 0) throw new IOException(string.Join("; ", required.Errors));
        var requested = requestedProjects.Select(project =>
        {
            var path = ValidatePath(root, project, mustExist: true);
            if (!new[] { ".csproj", ".fsproj", ".vbproj" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                throw new IOException($"Not a build project: {project}");
            return Path.GetRelativePath(root, path).Replace('\\', '/');
        }).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var projects = requested.Concat(required.Projects).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal).ToArray();
        var identity = Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        { root, branch, head, baseline, metadataDigest, requested, required = required.Projects, projects })));
        return new(requested, required.Projects, projects, identity, metadataDigest, stableMetadataDigest);
    }

    internal static string ValidatePath(string root, string path, bool mustExist)
    {
        root = Canonical(root);
        var absolute = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var relative = Path.GetRelativePath(root, absolute);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException($"Project/source path outside worker worktree: {path}");
        for (var current = absolute; current is not null; current = Path.GetDirectoryName(current))
        {
            if (Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Redirected worker build path: {current}");
        }
        if (mustExist && !File.Exists(absolute)) throw new IOException($"Project/input missing: {path}");
        return absolute;
    }

    private static Metadata ReadMetadata(string root) => JsonSerializer.Deserialize<Metadata>(File.ReadAllBytes(MetadataPath(root)))
        ?? throw new IOException("Empty worker build scope metadata.");

    private static void ValidateMetadata(string root, string branch, string common, string head, Metadata metadata)
    {
        if (metadata.Version != 1 || !SamePath(Canonical(metadata.WorktreeRoot), root) ||
            !SamePath(Canonical(metadata.GitCommonDirectory), common) || metadata.Branch != branch ||
            string.IsNullOrWhiteSpace(metadata.GoalId) || string.IsNullOrWhiteSpace(metadata.TaskId) ||
            string.IsNullOrWhiteSpace(metadata.DispatchIdentity) || string.IsNullOrWhiteSpace(metadata.IntegrationBranch) ||
            (branch.StartsWith("goal/", StringComparison.OrdinalIgnoreCase) &&
                !metadata.GoalId.StartsWith(branch[5..], StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Foreign or malformed worker build scope metadata.");
        var ancestry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var revision in new[] { metadata.GoalBaseline, metadata.DispatchBase })
        {
            if (revision is null || revision.Length is not (40 or 64) || !revision.All(Uri.IsHexDigit))
                throw new IOException("Worker build scope requires immutable commit identities.");
            CheckAncestry(revision, head);
        }
        CheckAncestry(metadata.GoalBaseline, metadata.DispatchBase);

        void CheckAncestry(string ancestor, string descendant)
        {
            if (ancestry.Add(ancestor + ":" + descendant))
            {
                var result = GitAncestryMemo.Shared.IsAncestor(common, ancestor, descendant, root);
                if (!result.Succeeded || result.DrainTimedOut)
                    throw new IOException($"Worker build scope Git merge-base failed (exit={result.ExitCode}): {result.Error.Trim()}");
            }
        }
    }

    private static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool SamePath(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

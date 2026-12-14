using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Authorizes protected content for one goal; ordinary paths never enter its fingerprint.
internal static class LandingDenylistOwnerGate
{
    internal const string HoldReasonPrefix = "landing-denylist owner approval required:";
    internal sealed record Result(
        IReadOnlyList<LandingDenylist.MatchResult> Matches, string Fingerprint, bool Approved, string HoldReason)
    {
        internal bool EvaluationFailed { get; init; }
    }

    internal static string ApproveCommand(string goalId, string candidate) =>
        $"approve-policy-change {goalId[..8]} {candidate} --text-file <reason-file>";

    internal static string ContentFingerprint(
        string executionDirectory, string baseRevision, string revision, IEnumerable<string> paths)
    {
        var candidateCommit = ResolveCommit(executionDirectory, revision)
            ?? throw new InvalidOperationException($"Cannot resolve approval revision {revision}.");
        var baseCommit = ResolveCommit(executionDirectory, baseRevision)
            ?? throw new InvalidOperationException($"Cannot resolve base revision {baseRevision}.");

        var runner = LandingExecutor.GitRunner;
        if (runner != (Func<string, string[], GitCli.GitResult>)GitCli.Run)
            return FingerprintPaths(executionDirectory, baseCommit, candidateCommit, paths,
                arguments => runner(executionDirectory, arguments));

        string[] repositoryArguments =
            ["rev-parse", "--path-format=absolute", "--git-path", "objects", "--git-path", "shallow"];
        var repositoryPaths = CheckGitResult(
            GitCli.RunWithUtf8Output(executionDirectory, repositoryArguments), repositoryArguments);
        var locations = repositoryPaths.Output.TrimEnd('\r', '\n').Split('\n');
        if (repositoryPaths.ExitCode != 0 || locations.Length != 2)
            throw new InvalidOperationException($"Cannot locate approval repository objects and shallow boundary: {repositoryPaths.Error}");

        // An empty Git directory supplies the diff settings and attributes. The source
        // repository supplies only the objects and the commit graph's shallow boundary.
        var directory = Directory.CreateDirectory(
            Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("landing-approval"), Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "refs"));
            File.WriteAllText(Path.Combine(directory, "HEAD"), "ref: refs/heads/unused\n");
            var sha256 = candidateCommit.Length == 64;
            if (sha256)
                File.WriteAllText(Path.Combine(directory, "config"),
                    "[core]\nrepositoryformatversion = 1\n[extensions]\nobjectformat = sha256\n");

            var absentFile = Path.Combine(directory, "absent");
            var environment = new Dictionary<string, string>
            {
                ["GIT_DIR"] = directory,
                ["GIT_COMMON_DIR"] = directory,
                ["GIT_WORK_TREE"] = directory,
                ["GIT_INDEX_FILE"] = Path.Combine(directory, "index"),
                ["GIT_OBJECT_DIRECTORY"] = locations[0].TrimEnd('\r'),
                ["GIT_SHALLOW_FILE"] = locations[1].TrimEnd('\r'),
                ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = "",
                ["GIT_GRAFT_FILE"] = absentFile,
                ["GIT_CONFIG_GLOBAL"] = absentFile,
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_CONFIG_COUNT"] = "1",
                ["GIT_CONFIG_KEY_0"] = "core.attributesFile",
                ["GIT_CONFIG_VALUE_0"] = absentFile,
                ["GIT_CONFIG_PARAMETERS"] = "",
                ["GIT_ATTR_NOSYSTEM"] = "1",
                ["GIT_ATTR_SOURCE"] = sha256
                    ? "6ef19b41225c5369f1c104d45d8d85efa9b057b53b14b4b9b939dd74decc5321"
                    : "4b825dc642cb6eb9a060e54bf8d69288fbee4904",
                ["GIT_DIFF_OPTS"] = "--unified=0"
            };
            var outputPath = Path.Combine(directory, "patch");
            return FingerprintPaths(executionDirectory, baseCommit, candidateCommit, paths, arguments =>
            {
                var result = GitCli.RunDirect(directory, null, environment, arguments);
                return result.Succeeded && !result.DrainTimedOut && result.ProcessStarted
                    ? result with { Output = File.ReadAllText(outputPath, Encoding.UTF8) }
                    : result;
            }, [$"--output={outputPath}"]);
        }
        finally
        {
            RecursiveDirectoryRemoval.Delete(directory);
        }
    }

    private static string FingerprintPaths(
        string executionDirectory, string baseCommit, string candidateCommit, IEnumerable<string> paths,
        Func<string[], GitCli.GitResult> runDiff, string[]? outputArguments = null)
    {
        var lines = new StringBuilder("landing-goal-patch-v2\n");
        foreach (var path in paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            string[] arguments =
                ["--no-replace-objects", "--literal-pathspecs", "-c", "core.quotePath=true", "-c", "core.bigFileThreshold=512m",
                "diff", "--no-ext-diff", "--no-textconv",
                "--no-color", "--no-renames", "--no-relative", "--no-prefix", "-U0", "--inter-hunk-context=0",
                "--indent-heuristic", "--diff-algorithm=myers", "--ignore-submodules=none", "--submodule=short",
                .. (outputArguments ?? []), $"{baseCommit}...{candidateCommit}", "--", path];
            var diff = CheckGitResult(runDiff(arguments), arguments);
            if (diff.ExitCode != 0)
                throw new InvalidOperationException($"Cannot diff protected path {path} at {candidateCommit}: {diff.Error}");

            lines.Append(path).Append('\t');
            if (diff.Output.Length == 0)
            {
                lines.Append("unchanged\n");
                continue;
            }

            var (mode, objectId) = ReadCandidateEntry(executionDirectory, candidateCommit, path);
            var patch = ReadContentPatch(diff.Output, mode);
            if (patch is not null)
                lines.Append("patch:").Append(Hash(patch));
            else
            {
                lines.Append("fail-closed:").Append(mode);
                if (objectId is not null) lines.Append(' ').Append(objectId);
            }
            lines.Append('\n');
        }
        return "v1:" + Hash(lines.ToString());
    }

    private static string? ReadContentPatch(string output, string mode)
    {
        if (mode is not ("100644" or "100755" or "absent") || output.Contains('\uFFFD') || output.Contains('\0'))
            return null;

        var patch = new StringBuilder().Append("mode ").Append(mode).Append('\n');
        var hasContentLines = false;
        var inHunk = false;
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                inHunk = false;
            else if (line.StartsWith("@@ ", StringComparison.Ordinal))
                inHunk = true;
            else if (inHunk && line.Length != 0 && line[0] is '+' or '-' or '\\')
            {
                hasContentLines |= line[0] is '+' or '-';
                patch.Append(line).Append('\n');
            }
            // A deleted link or gitlink can have a synthetic hunk even when the new entry is a regular file.
            else if (!inHunk && (line is "deleted file mode 120000" or "deleted file mode 160000"
                or "old mode 120000" or "old mode 160000"))
                return null;
        }
        return hasContentLines ? patch.ToString() : null;
    }

    private static (string Mode, string? ObjectId) ReadCandidateEntry(string directory, string revision, string path)
    {
        var listing = Git(directory, ["--no-replace-objects", "--literal-pathspecs", "ls-tree", "-z", revision, "--", path]);
        if (listing.ExitCode != 0)
            throw new InvalidOperationException($"Cannot read protected path {path} at {revision}: {listing.Error}");
        if (listing.Output.Length == 0) return ("absent", null);

        var tab = listing.Output.IndexOf('\t');
        if (tab > 0 && listing.Output.IndexOf('\0') == listing.Output.Length - 1)
        {
            var fields = listing.Output[..tab].Split(' ');
            if (fields.Length == 3 && fields[0].Length == 6 && fields[0].All(digit => digit is >= '0' and <= '7') &&
                AcceptancePolicyChangeDecision.IsFullSha(fields[2]))
                return (fields[0], fields[2]);
        }
        throw new InvalidOperationException($"Invalid tree entry for protected path {path} at {revision}.");
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static Result Evaluate(
        string executionDirectory, LandingDenylist denylist, ICollaborationItemStore decisions,
        string goalId, string mainRevision, string candidateHeadRevision, IEnumerable<string> changedPaths)
    {
        var matches = denylist.Match(changedPaths);
        if (matches.Count == 0) return new(matches, string.Empty, true, string.Empty);
        var fingerprint = "unavailable";
        string? diagnostic = null;
        try
        {
            var paths = matches.Select(match => match.Path).Distinct(StringComparer.Ordinal).ToArray();
            fingerprint = ContentFingerprint(executionDirectory, mainRevision, candidateHeadRevision, paths);
            if (AcceptancePolicyChangeDecision.IsApprovedAsync(decisions, goalId, candidateHeadRevision).GetAwaiter().GetResult())
                return new(matches, fingerprint, true, string.Empty);
            var prefix = AcceptancePolicyChangeDecision.RequestId(goalId, string.Empty);
            foreach (var request in decisions.ListDecisionRequestsAsync(goalId).GetAwaiter().GetResult())
            {
                if (!request.Id.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var sha = request.Id[prefix.Length..];
                if (!AcceptancePolicyChangeDecision.IsApprovedAsync(decisions, goalId, sha).GetAwaiter().GetResult() ||
                    ResolveCommit(executionDirectory, sha) is null) continue;
                if (ContentFingerprint(executionDirectory, mainRevision, sha, paths) == fingerprint)
                    return new(matches, fingerprint, true, string.Empty);
            }
        }
        catch (Exception exception)
        {
            diagnostic = $"main={mainRevision} {exception.Message.Replace('\r', ' ').Replace('\n', ' ')}";
        }
        var goalPrefix = goalId[..8];
        var reason = $"{HoldReasonPrefix} goal={goalPrefix} candidate={candidateHeadRevision}" +
            string.Concat(matches.Select(match => $" rule={match.RuleId} path={match.Path}")) +
            $" fingerprint={fingerprint} approve: {ApproveCommand(goalId, candidateHeadRevision)}";
        if (diagnostic is not null) reason += $" diagnostic={diagnostic}";
        return new(matches, fingerprint, false, reason) { EvaluationFailed = diagnostic is not null };
    }

    private static string? ResolveCommit(string directory, string revision)
    {
        var result = Git(directory, ["rev-parse", "--verify", "--quiet", $"{revision}^{{commit}}"]);
        if (result.ExitCode == 1) return null;
        var commit = result.Output.Trim();
        if (result.ExitCode != 0 || !AcceptancePolicyChangeDecision.IsFullSha(commit))
            throw new InvalidOperationException($"Cannot resolve revision {revision}: {result.Error}");
        return commit;
    }

    private static GitCli.GitResult Git(string directory, string[] arguments) =>
        CheckGitResult(LandingExecutor.GitRunner(directory, arguments), arguments);

    private static GitCli.GitResult CheckGitResult(GitCli.GitResult result, string[] arguments)
    {
        if (!result.ProcessStarted) throw new InvalidOperationException($"Git did not start: {result.Error}");
        if (result.DrainTimedOut) throw new InvalidOperationException($"Git output drain timed out: {string.Join(' ', arguments)}");
        return result;
    }
}

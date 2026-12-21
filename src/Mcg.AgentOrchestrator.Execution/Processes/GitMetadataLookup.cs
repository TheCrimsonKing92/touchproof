using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Each answer is proved from current metadata. A decline belongs to the caller's normal Git path.
internal static class GitMetadataLookup
{
    internal readonly record struct Answer(int ExitCode, string Output, string Error);

    private static readonly AsyncLocal<bool> LandingRefReads = new();
    private static readonly AsyncLocal<DelegatedRefRead?> DelegatedRead = new();
    private sealed record DelegatedRefRead(string Directory, string[] Arguments);

    internal static T WithLandingRefReads<T>(Func<T> read)
    {
        var previous = LandingRefReads.Value;
        LandingRefReads.Value = true;
        try { return read(); }
        finally { LandingRefReads.Value = previous; }
    }

    // Keep the general GitCli interception limited to its existing argument shapes.
    internal static bool IsLookupShape(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 2 && arguments[0] == "branch" && arguments[1] == "--show-current") return true;
        if (arguments.Count < 2 || arguments[0] != "rev-parse") return false;
        if (arguments[1] == "--verify") return arguments.Count == 3;
        var offset = arguments[1] == "--path-format=absolute" ? 2 : 1;
        if (arguments.Count <= offset) return false;
        return arguments[offset] == "--git-path" ? arguments.Count == offset + 2 :
            arguments.Count == offset + 1 && arguments[offset] is "--show-toplevel" or "--git-dir" or
                "--git-common-dir" or "--is-inside-work-tree";
    }

    internal static bool TryAnswer(string directory, IReadOnlyList<string> arguments,
        Func<string, string?> environment, out string output)
    {
        output = string.Empty;
        if (DelegatedRead.Value is { } delegated && delegated.Directory == directory &&
            arguments.SequenceEqual(delegated.Arguments))
        {
            if (!TryAnswerLandingRef(directory, arguments, environment, out var landingAnswer)) return false;
            output = landingAnswer.Output;
            return true;
        }
        if (!IsLookupShape(arguments) || !TryAnswerRead(directory, arguments, environment, out var answer) ||
            answer.ExitCode != 0) return false;
        output = answer.Output;
        return true;
    }

    internal static GitCli.GitResult Run(string directory, string[] arguments,
        Func<string, string[], GitCli.GitResult> runner)
    {
        if (LandingRefReads.Value && LandingRevision(arguments) is not null)
        {
            if (runner == GitCli.Run)
                return TryAnswerLandingRef(directory, arguments, Environment.GetEnvironmentVariable, out var landingAnswer)
                    ? new GitCli.GitResult(landingAnswer.ExitCode, landingAnswer.Output, landingAnswer.Error)
                    : runner(directory, arguments);

            // Interceptors own the result. Only a matching GitCli delegation can use the proof.
            var previous = DelegatedRead.Value;
            DelegatedRead.Value = new(directory, (string[])arguments.Clone());
            try { return runner(directory, arguments); }
            finally { DelegatedRead.Value = previous; }
        }
        if (runner == GitCli.Run && TryAnswerRead(directory, arguments, Environment.GetEnvironmentVariable, out var answer))
            // Legacy callers use ProcessStarted as part of their success contract, as in GitCli.Run.
            return new GitCli.GitResult(answer.ExitCode, answer.Output, answer.Error);
        return runner(directory, arguments);
    }

    internal static bool TryAnswerRead(string directory, IReadOnlyList<string> arguments,
        Func<string, string?> environment, out Answer answer)
    {
        answer = default;
        try
        {
            if (arguments is ["rev-parse", var revision] && !revision.StartsWith('-'))
                return TryAnswerRevision(directory, revision, verify: false, environment, out answer);
            if (arguments is ["rev-parse", "--verify", var verifiedRevision])
                return TryAnswerRevision(directory, verifiedRevision, verify: true, environment, out answer);
            if (arguments.Count > 0 && arguments[0] == "symbolic-ref")
                return TryAnswerSymbolicHead(directory, arguments, environment, out answer);
            if (!IsLookupShape(arguments)) return false;

            if (arguments is ["branch", "--show-current"])
            {
                if (!GitRefFileResolver.TryResolveFullReference(directory, "HEAD", out _, environment) ||
                    !GitRevisionReader.TryReadCurrentBranch(directory, out var name, environment) ||
                    name is not null && !name.All(char.IsAscii)) return false;
                answer = new Answer(0, name is null ? string.Empty : name + "\n", string.Empty);
                return true;
            }
            // Git's native output encoding and canonical Windows path spelling must be proved.
            if (!GitPathQuery.TryQuery(directory, arguments.Skip(1).ToArray(), environment, out var path) ||
                !HasProvenPathOutput(directory, path))
                return false;
            answer = new Answer(0, path + "\n", string.Empty);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool HasProvenPathOutput(string directory, string path)
    {
        try
        {
            return path.All(char.IsAscii) &&
                (!OperatingSystem.IsWindows() || GitWindowsDirectoryPath.HasExactSpelling(directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static string? LandingRevision(IReadOnlyList<string> arguments)
    {
        var revision = arguments switch
        {
            ["rev-parse", var plain] => plain,
            ["rev-parse", "--verify", var verified] => verified,
            _ => null,
        };
        return revision is not null && (revision == "HEAD" || GitRefStoreReader.IsFullReference(revision))
            ? revision : null;
    }

    private static bool TryAnswerLandingRef(string directory, IReadOnlyList<string> arguments,
        Func<string, string?> environment, out Answer answer)
    {
        answer = default;
        var revision = LandingRevision(arguments);
        if (revision is null) return false;
        try
        {
            if (GitPathQuery.RefusingEnvironmentVariables.Any(name => environment(name) is not null) ||
                environment("GIT_REPLACE_REF_BASE") is not null || environment("GIT_NO_REPLACE_OBJECTS") is not null ||
                arguments.Count == 2 && GitLookupDirectoryProbe.EntryExists(Path.Combine(directory, revision)))
                return false;

            var relaxation = new GitConfigProofRelaxation(AcceptTrustCtimeBoolean: true, AcceptBareForLinkedWorktree: true);
            bool Locate(out string git, out string common) =>
                GitRevisionReader.TryLocateRefStore(directory, environment, out git, out common,
                    configRelaxation: relaxation);
            if (!Locate(out var gitDirectory, out var commonDirectory)) return false;
            var provedRelaxation = GitRevisionReader.ConfirmConfigRelaxation(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), gitDirectory, commonDirectory, relaxation);
            if (!GitRefStoreReader.TryResolve(gitDirectory, commonDirectory, revision, GitRefReadPolicy.GitParity,
                () => Locate(out var finalGit, out var finalCommon) && finalGit == gitDirectory &&
                    finalCommon == commonDirectory, out var id, provedRelaxation)) return false;
            answer = new Answer(0, id + "\n", string.Empty);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryAnswerRevision(string directory, string revision, bool verify,
        Func<string, string?> environment, out Answer answer)
    {
        answer = default;
        var resolved = verify
            ? GitRefFileResolver.TryResolveFullReference(directory, revision, out var id, environment)
            : GitRefFileResolver.TryResolve(directory, revision, out id, environment);
        if (resolved)
        {
            answer = new Answer(0, id + "\n", string.Empty);
            return true;
        }
        if (revision != "HEAD" || environment("LC_ALL") is not ("C" or "POSIX") ||
            !GitRefFileResolver.TryConfirmUnbornHead(directory, environment) ||
            !verify && GitLookupDirectoryProbe.EntryExists(Path.Combine(directory, "HEAD"))) return false;

        // In the C locale these are Git's diagnostics for a single unresolved HEAD.
        answer = verify ? new Answer(128, string.Empty, "fatal: Needed a single revision\n") :
            new Answer(128, "HEAD\n", "fatal: ambiguous argument 'HEAD': unknown revision or path not in the working tree.\n" +
                "Use '--' to separate paths from revisions, like this:\n'git <command> [<revision>...] -- [<file>...]'\n");
        return true;
    }

    private static bool TryAnswerSymbolicHead(string directory, IReadOnlyList<string> arguments,
        Func<string, string?> environment, out Answer answer)
    {
        answer = default;
        if (arguments.Count is < 3 or > 4 || arguments[^1] != "HEAD") return false;
        var quiet = false;
        var shortName = false;
        for (var i = 1; i < arguments.Count - 1; i++)
        {
            if (arguments[i] is "-q" or "--quiet" && !quiet) quiet = true;
            else if (arguments[i] == "--short" && !shortName) shortName = true;
            else return false;
        }
        if (!GitRefFileResolver.TryReadSymbolicHead(directory, environment, shortName, out var head)) return false;
        if (head is null && !quiet) return false;
        answer = head is null ? new Answer(1, string.Empty, string.Empty) : new Answer(0, head + "\n", string.Empty);
        return true;
    }
}

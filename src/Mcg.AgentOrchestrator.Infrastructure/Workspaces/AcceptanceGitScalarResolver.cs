using System.Diagnostics;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceGitScalarResolver
{
    internal static string? Resolve(string worktreePath, params string[] arguments)
    {
        var handled = GitMetadataLookup.TryAnswerRead(worktreePath, arguments, Environment.GetEnvironmentVariable, out var answer);
        var isRevision = arguments is ["rev-parse", string revision] && !revision.StartsWith('-');
        if (isRevision)
            GitAncestryMemo.RecordResolverResult(handled);
        if (handled) return answer.ExitCode == 0 ? ParseSha(answer.Output) : null;
        if (isRevision && GitRepositoryAbsenceProof.TryConfirmAbsent(worktreePath, Environment.GetEnvironmentVariable))
            return null;

        try
        {
            if (arguments is ["merge-base", var first, var second] && !first.StartsWith('-') && !second.StartsWith('-'))
                return CommitPairReadMemo.Shared.ResolveMergeBaseScalar(worktreePath, first, second);
            var startInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = worktreePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);
            using var process = GitExecutable.Prepare(startInfo)
                ? HandleListProcessLauncher.StartSuppressed(startInfo)
                : HandleListProcessLauncher.Start(startInfo);
            if (!process.WaitForExit(GitCli.DefaultTimeoutMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return process.ExitCode == 0 ? ParseSha(process.StandardOutput.ReadToEnd()) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }

        static string? ParseSha(string output) => output.Trim() is { Length: >= 7 } sha && sha.All(Uri.IsHexDigit)
            ? sha : null;
    }
}

using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliUserPathSweepCommand
{
    internal const string Name = "user-path-sweep";

    internal static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0].Equals(Name, StringComparison.OrdinalIgnoreCase);

    internal static int Run(IReadOnlyList<string> args) =>
        Run(args, new WindowsUserPathReader(), new WindowsUserPathWriter(), UserPathSandboxClassifier.ForCurrentUser,
            () => Path.Combine(HostLedgerStateDirectory.Resolve(OrchestratorWorkspace.ResolveRepoRoot()), "user-path-backups"),
            TimeProvider.System, Console.Out, Console.Error);

    internal static int Run(IReadOnlyList<string> args, IUserPathReader reader, IUserPathWriter writer,
        Func<UserPathSandboxClassifier> createClassifier, Func<string> resolveBackupDirectory, TimeProvider clock,
        TextWriter output, TextWriter error)
    {
        if (!IsCommand(args) || args.Count > 2 ||
            (args.Count == 2 && !args[1].Equals("--apply", StringComparison.OrdinalIgnoreCase)))
        {
            error.WriteLine(CliCommandHelp.UserPathSweepUsage);
            return 1;
        }

        var stage = "read";
        try
        {
            var prior = reader.Read();
            if (!prior.IsAvailable || prior.Value is not { } rawPath || prior.ValueKind is not { } kind)
                throw new InvalidOperationException(prior.UnavailableReason ?? "User PATH is missing.");

            var classifier = createClassifier();
            if (args.Count == 1)
            {
                var staleEntries = new List<string>();
                var assessment = classifier.Classify(rawPath, staleEntries);
                output.WriteLine($"User PATH: length={assessment.LengthChars} entries={assessment.EntryCount} stale_sandbox_entries={assessment.StaleSandboxEntryCount}");
                foreach (var entry in staleEntries) output.WriteLine($"stale {entry}");
                return 0;
            }

            var cleaned = classifier.RemoveStaleEntries(rawPath);
            stage = "backup";
            var backup = WriteBackup(resolveBackupDirectory(), clock, rawPath);
            output.WriteLine($"backup={backup}");

            stage = "write";
            var write = writer.Write(cleaned, kind);
            if (!write.Succeeded)
                throw new InvalidOperationException(write.FailureReason ?? "Could not store the cleaned user PATH.");

            stage = "verify";
            var final = reader.Read();
            if (!final.IsAvailable || final.Value is not { } stored || final.ValueKind is null)
                throw new InvalidOperationException(final.UnavailableReason ?? "User PATH is missing after the write.");
            if (classifier.Classify(stored).StaleSandboxEntryCount > 0)
                throw new InvalidOperationException("Stale sandbox entries remain after the write.");
            if (!string.Equals(stored, cleaned, StringComparison.Ordinal) || final.ValueKind != kind)
                throw new InvalidOperationException("Stored user PATH or registry value kind differs from the requested write.");

            output.WriteLine($"User PATH: before_length={rawPath.Length} after_length={stored.Length}");
            return 0;
        }
        catch (Exception exception)
        {
            error.WriteLine($"Error: user PATH {stage} failed: {exception.Message}");
            return 1;
        }
    }

    private static string WriteBackup(string directory, TimeProvider clock, string rawPath)
    {
        Directory.CreateDirectory(directory);
        var timestamp = clock.GetUtcNow().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var file = Path.Combine(directory, $"user-path-backup-{timestamp}-{Guid.NewGuid():N}.txt");
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(rawPath);
        return file;
    }
}

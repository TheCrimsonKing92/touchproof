namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class RemoteLaneRunnerTailDiagnostics
{
    private const string Prefix = "assembly-temp-cleanup";
    private const int MaxLines = 20;

    internal static IReadOnlyList<string> Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return [];

        var lines = new List<string>();
        var omitted = 0;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (!line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                if (lines.Count < MaxLines) lines.Add(line);
                else omitted++;
            }
        }
        catch (Exception)
        {
            // An unreadable tail is unavailable evidence, even if some lines were read.
            return [];
        }

        if (omitted > 0)
            lines.Add(FormattableString.Invariant($"{Prefix}: {omitted} additional matching lines omitted"));
        return lines;
    }

    internal static string AppendTo(string reason, string tailPath)
    {
        var lines = Read(tailPath);
        return lines.Count == 0 ? reason : $"{reason}\nRunner tail diagnostics:\n{string.Join('\n', lines)}";
    }
}

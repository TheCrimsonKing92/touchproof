using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal static class IncompleteScopeBlockerRequest
{
    private const string Prefix = "exact-blocker - ";
    private static readonly Regex WriteDenial = new(
        @"\b(?:write-denials|cannot[\s-]+write|access[\s-]+denied|integrity[\s-]+mismatch)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Consume the whole reference so an absolute path or URL cannot yield a relative suffix.
    private static readonly Regex Reference = new(
        """`[^`\r\n]+`|"[^"\r\n]+"|'[^'\r\n]+'|[^\s,;]+""",
        RegexOptions.CultureInvariant);
    private static readonly Regex RelativeFile = new(
        """\A(?:[\w.-][\w. -]*[/\\])*[\w.-][\w. -]*(?::[0-9]+(?:-[0-9]+)?)?\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> RootFileExtensions = new(StringComparer.Ordinal)
    {
        ".cs", ".csproj", ".fs", ".fsproj", ".sln", ".slnx", ".props", ".targets", ".config",
        ".json", ".xml", ".md", ".txt", ".yml", ".yaml", ".toml", ".ps1", ".cmd", ".bat",
        ".sh", ".py", ".js", ".ts", ".tsx", ".html", ".css", ".sql", ".razor", ".cshtml"
    };

    internal static string? BuildQuestion(TaskSpec task, TaskVerificationRecord verification)
    {
        if (task.RequiredRole != AgentRole.Developer ||
            WorkerResultBlockers.GetAssignedScopeComplete(verification) is not false ||
            verification.WriteIntegrityObservation is not null || verification.WriteIntegrityEvidence is not null ||
            !WorkerResultBlockers.TryFindBlocker(verification, out var blocker) ||
            !blocker.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ||
            WriteDenial.IsMatch(blocker))
            return null;

        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var requests = new List<string>();
        foreach (Match reference in Reference.Matches(blocker[Prefix.Length..]))
        {
            var path = reference.Value.TrimStart('(', '[').TrimEnd('.', ',', ';', ':', ')', ']', '!', '?')
                .Trim('`', '"', '\'');
            // Quoted prose can introduce a path. Keep spaces within its later segments.
            var separator = path.IndexOfAny(['/', '\\']);
            if (separator > 0 && path[..separator].Contains(' '))
                path = path[(path.LastIndexOf(' ', separator) + 1)..];

            if (!RelativeFile.IsMatch(path) || path.Split('/', '\\').Any(segment => segment is "." or ".."))
                continue;

            var file = path.Split(':')[0];
            // A delimited path can name an extensionless file. Bare prose such as "and/or" cannot.
            var delimited = reference.Value[0] is '`' or '"' or '\'';
            // At the repository root a dot alone could just indicate a version or a type name.
            if (separator < 0 && (file.Contains(' ') || !RootFileExtensions.Contains(Path.GetExtension(file))))
                continue;
            if (!delimited && !Path.GetExtension(file).Any(char.IsLetter))
                continue;

            // Grant eligibility recognizes a single line citation. The evidence retains the range.
            var rangeStart = path.IndexOf('-', file.Length);
            if (rangeStart >= 0)
                path = path[..rangeStart];

            if (paths.Add(file.Replace('\\', '/')))
                requests.Add($"Request access to `{path}` to complete the assigned implementation.");
        }

        if (requests.Count == 0)
            return null;

        var outcome = DispatchFailureClassifier.Classify(task, verification, verification.ProviderFailureKind);
        if (!TaskOutcomeClassifier.IsIncompleteScopeDeclaration(TaskOutcomeClassifier.TryExtractRule(outcome.ClassifierReceipt)))
            return null;

        // Recording appends the original blocker as evidence before registering the question.
        return string.Join(Environment.NewLine, requests);
    }
}

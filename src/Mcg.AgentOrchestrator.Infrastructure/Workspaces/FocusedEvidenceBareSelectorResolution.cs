using System.Text.RegularExpressions;
using DeclaredType = Mcg.AgentOrchestrator.Infrastructure.FocusedEvidenceDeclarationFacts.DeclaredType;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;
using FocusedEvidenceFilterToken = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.FocusedEvidenceFilterToken;
using FocusedEvidenceTokenKind = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.FocusedEvidenceTokenKind;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class FocusedEvidenceBareSelectorResolution
{
    internal static string DescribeFilenameMatches(
        string worktreePath, string request, AcceptanceGateEngineSettings settings, string offendingToken)
    {
        var token = offendingToken.Trim();
        var selector = Regex.Match(token, @"^(?:FullyQualifiedName\s*~\s*)?(?<name>[A-Za-z_][A-Za-z0-9_.]*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!selector.Success) return string.Empty;

        // An unresolved dotted selector can name a qualified class or a class followed by a method.
        var name = selector.Groups["name"].Value;
        var components = name.Split('.');
        var stems = components.TakeLast(2).ToHashSet(StringComparer.Ordinal);
        try
        {
            var projects = new List<string>();
            foreach (var item in request.Split(';'))
            {
                var separator = item.IndexOf(':');
                var expression = item[(separator + 1)..];
                if (!expression.Split(['&', '|', '(', ')'], StringSplitOptions.TrimEntries)
                        .Contains(token, StringComparer.Ordinal)) continue;
                var project = InfrastructureTestsProject;
                if (separator >= 0 && !FocusedEvidenceRequestResolver.TryResolveFocusedEvidenceProject(
                        item[..separator], settings, out project)) continue;
                if (project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                    !projects.Contains(project, StringComparer.OrdinalIgnoreCase)) projects.Add(project);
            }
            // If multiple projects use the same token, resolution stops at the first project that rejects it.
            var target = projects.Count == 1 ? projects[0] : projects.FirstOrDefault(project =>
                !FocusedEvidenceRequestResolver.TryResolveFocusedEvidenceSelection(
                    worktreePath, project, offendingToken, name, out _, out _));
            if (target is null) return string.Empty;

            var classes = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(worktreePath, target)
                .Where(path => stems.Contains(Path.GetFileNameWithoutExtension(path)))
                .SelectMany(path => ReadDeclaredClasses(path, worktreePath)).Distinct();
            var names = classes.GroupBy(item => item.SimpleName, StringComparer.Ordinal)
                .SelectMany(group => group.Count() == 1 ? new[] { group.Key } : group.Select(item => item.QualifiedName))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return names.Length == 0 ? string.Empty : $" Matching test source files declare: {string.Join(", ", names)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Source suggestions are optional. The recorded rejection remains authoritative.
        }
        return string.Empty;
    }

    internal static FocusedEvidenceParsedRootCache.DeclaredTypeName[] ReadDeclaredClasses(string path, string worktreePath)
    {
        try
        {
            return FocusedEvidenceDeclarationFactStore.Current.Read(path, worktreePath).Types
                .Where(type => type.IsClassOrNonStructRecord).Select(type => type.Name).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static bool TryResolve(
        Func<IEnumerable<string>> discoverSourceFiles,
        string project,
        string originalToken,
        string value,
        out FocusedEvidenceFilterToken selection,
        out FocusedEvidenceRejection rejection)
    {
        var index = new FocusedEvidenceSourceIndex(Environment.CurrentDirectory,
            (_, _) => discoverSourceFiles(), (path, _) => FocusedEvidenceDeclarationFactStore.Current.Read(path));
        return TryResolve(index, project, originalToken, value, out selection, out rejection);
    }

    internal static bool TryResolve(
        FocusedEvidenceSourceIndex sourceIndex, string project, string originalToken, string value,
        out FocusedEvidenceFilterToken selection, out FocusedEvidenceRejection rejection)
    {
        selection = new FocusedEvidenceFilterToken(
            originalToken, $"FullyQualifiedName~{value}", FocusedEvidenceTokenKind.Class, value, value);
        rejection = new FocusedEvidenceRejection(
            FocusedEvidenceRejectionCode.UnresolvableSelection,
            originalToken,
            $"focused evidence selection '{originalToken}' could not be resolved");
        var owners = new SortedDictionary<string, (string SimpleName, string RunnerName)>(StringComparer.Ordinal);
        try
        {
            var sourceFiles = sourceIndex.CompileItems(project);
            if (sourceFiles.Count == 0)
            {
                return true;
            }

            foreach (var path in sourceFiles)
            {
                var source = sourceIndex.Text(path);
                if (!source.Contains(value, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var (type, runnerName) in RunnerNames(sourceIndex.Facts(path)))
                {
                    if (type.SimpleName.Contains(value, StringComparison.Ordinal))
                        return true;

                    if (type.TestMethodNames.Contains(value))
                        owners[type.QualifiedName] = (type.SimpleName, runnerName);
                }
            }

            if (owners.Count == 1)
            {
                var (owner, runnerName) = owners.Single().Value;
                var otherNamespaces = !runnerName.Contains('.') && runnerName.Contains(value, StringComparison.OrdinalIgnoreCase)
                    ? FindNamespacedOwners(sourceIndex, sourceFiles, owner, runnerName)
                    : [];
                selection = new FocusedEvidenceFilterToken(
                    originalToken, $"FullyQualifiedName={runnerName}&Name~{value}",
                    FocusedEvidenceTokenKind.Method, $"{owner}.{value}", owner, runnerName,
                    otherNamespaces.Length == 0 ? null : otherNamespaces);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Preserve the historical class fallback when source discovery cannot establish ownership.
            return true;
        }

        selection = null!;
        rejection = new FocusedEvidenceRejection(
            FocusedEvidenceRejectionCode.UnresolvableSelection,
            originalToken,
            owners.Count == 0
                ? $"focused evidence selection '{originalToken}' does not resolve to a class or method in {GoalAcceptanceVerifier.ProjectLabel(project)}"
                : $"focused evidence selection '{originalToken}' is ambiguous in {GoalAcceptanceVerifier.ProjectLabel(project)}; candidates: {string.Join(", ", owners.Keys)}");
        return false;
    }

    private static IEnumerable<(DeclaredType Type, string RunnerName)> RunnerNames(FocusedEvidenceDeclarationFacts facts)
    {
        // Facts follow syntax preorder. Only separators between containing types become '+'.
        var ancestors = new Stack<(string QualifiedName, string RunnerName)>();
        foreach (var type in facts.Types)
        {
            var runner = type.QualifiedName;
            if (type.Shape.IsNested)
            {
                var parent = type.QualifiedName[..^(type.SimpleName.Length + 1)];
                while (ancestors.Peek().QualifiedName != parent)
                    ancestors.Pop();
                runner = ancestors.Peek().RunnerName + "+" + type.SimpleName;
            }
            else
                ancestors.Clear();

            ancestors.Push((type.QualifiedName, runner));
            yield return (type, runner);
        }
    }

    private static string[] FindNamespacedOwners(FocusedEvidenceSourceIndex sourceIndex,
        IEnumerable<string> sourceFiles, string simpleName, string globalOwner)
    {
        // xUnit has no exact global-namespace query segment. Exclude namespaces whose types
        // share the global owner's runner class segment.
        var namespaces = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in sourceFiles)
        {
            if (!sourceIndex.Text(path).Contains(simpleName, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var (type, runnerName) in RunnerNames(sourceIndex.Facts(path)))
            {
                if (!type.SimpleName.Equals(simpleName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var namespaceEnd = runnerName.LastIndexOf('.');
                if (namespaceEnd >= 0 && runnerName[(namespaceEnd + 1)..].Equals(globalOwner, StringComparison.OrdinalIgnoreCase))
                    namespaces.Add(runnerName[..namespaceEnd]);
            }
        }

        return namespaces.ToArray();
    }
}

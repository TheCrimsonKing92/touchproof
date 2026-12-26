using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum SoloRepairTestIdentityPresence { Unknown, Present, Absent }

internal sealed record SoloRepairTestSourceScan(bool Complete, IReadOnlyList<AcceptanceTestClassSource> Sources,
    IReadOnlyList<string> ScannedRoots, string? Reason = null)
{
    internal IReadOnlySet<string>? ConditionalClassNames { get; init; }
    internal ILookup<string, TypeDeclarationSyntax>? OmittedDeclarations { get; init; }

    internal static SoloRepairTestSourceScan Unknown(string reason) => new(false, [], [], reason);
}

internal sealed class SoloRepairTestIdentityAbsence(string candidate, string main, Func<string, SoloRepairTestSourceScan> readScan)
{
    private static readonly HashSet<string> TestFreeFrameworkInterfaces = new(StringComparer.Ordinal)
    {
        "IDisposable",
        "IAsyncDisposable",
        "System.IDisposable",
        "System.IAsyncDisposable",
        "IAsyncLifetime",
        "Xunit.IAsyncLifetime"
    };

    private readonly Lazy<SoloRepairTestSourceScan> _candidateScan = new(() => readScan(candidate));
    private readonly Lazy<SoloRepairTestSourceScan> _mainScan = new(() => readScan(main));

    internal SoloRepairTestIdentityPresence Decide(string identity, string? project)
    {
        if (string.IsNullOrWhiteSpace(project)) return SoloRepairTestIdentityPresence.Unknown;
        project = project.Replace('\\', '/');
        if (!project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            project.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." or "bin" or "obj"))
            return SoloRepairTestIdentityPresence.Unknown;

        if (!TrySplitIdentity(identity, out var className, out var method))
            return SoloRepairTestIdentityPresence.Unknown;

        var atCandidate = Classify(className, method, project, _candidateScan.Value);
        if (atCandidate != SoloRepairTestIdentityPresence.Absent || candidate == main) return atCandidate;
        return Classify(className, method, project, _mainScan.Value);
    }

    internal static bool TrySplitIdentity(string identity, out string className, out string method)
    {
        className = method = string.Empty;
        var suffix = identity.IndexOfAny(['(', '[', '<']);
        // A qualified segment after a suffix can belong to a generic or nested type name.
        if (suffix >= 0 && Regex.IsMatch(identity.AsSpan(suffix), @"[)>\]]\s*[.+]"))
            return false;

        var qualifiedMethod = suffix < 0 ? identity : identity[..suffix];
        var separator = qualifiedMethod.LastIndexOf('.');
        if (separator <= 0) return false;
        className = qualifiedMethod[..separator];
        method = qualifiedMethod[(separator + 1)..];
        if (!SyntaxFacts.IsValidIdentifier(method) || !className.Split(['.', '+']).All(SyntaxFacts.IsValidIdentifier))
            return false;

        return true;
    }

    private static SoloRepairTestIdentityPresence Classify(
        string className, string method, string project, SoloRepairTestSourceScan scan)
    {
        if (!scan.Complete || !scan.ScannedRoots.Any(root => project.StartsWith(root + "/", StringComparison.Ordinal)))
            return SoloRepairTestIdentityPresence.Unknown;
        var shortName = className[(className.LastIndexOfAny(['.', '+']) + 1)..];
        var withoutMatch = scan.ConditionalClassNames?.Contains(shortName) == true
            ? SoloRepairTestIdentityPresence.Unknown
            : SoloRepairTestIdentityPresence.Absent;
        var sources = scan.Sources.Where(source => source.FullName == className).ToArray();
        var omitted = scan.OmittedDeclarations?[className].ToArray() ?? [];
        if (sources.Length == 0)
            return omitted.Length == 0 ? withoutMatch : ClassifyDeclarations(omitted, method, withoutMatch);

        if (sources.Length != 1 || sources[0].SourcePaths.Count == 0) return SoloRepairTestIdentityPresence.Unknown;
        var syntax = CSharpSyntaxTree.ParseText(sources[0].SourceText);
        if (syntax.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error))
            return SoloRepairTestIdentityPresence.Unknown;

        var declarations = syntax.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Where(type => AcceptanceTestClassSourceScanner.NameOf(type) == className)
            .Concat<TypeDeclarationSyntax>(omitted).ToArray();
        if (sources[0].SourcePaths.Count != 1) withoutMatch = SoloRepairTestIdentityPresence.Unknown;
        return ClassifyDeclarations(declarations, method, withoutMatch);
    }

    private static SoloRepairTestIdentityPresence ClassifyDeclarations(
        TypeDeclarationSyntax[] declarations, string method, SoloRepairTestIdentityPresence withoutMatch)
    {
        if (declarations.SelectMany(type => type.Members.OfType<MethodDeclarationSyntax>())
            .Any(member => member.Identifier.ValueText == method))
            return SoloRepairTestIdentityPresence.Present;

        // The scan must expose the whole declaration, including any conditional methods.
        if (declarations.Length != 1 ||
            (declarations[0].BaseList is { } bases &&
                !bases.Types.All(entry => TestFreeFrameworkInterfaces.Contains(entry.Type.ToString()))) ||
            declarations[0].Modifiers.Any(SyntaxKind.PartialKeyword) ||
            declarations[0].DescendantTrivia().Any(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)))
            return SoloRepairTestIdentityPresence.Unknown;

        return withoutMatch;
    }

    internal static SoloRepairTestSourceScan ReadScan(OrchestratorWorkspace workspace, string revision)
    {
        if (!GitRevisionReader.IsBranchObjectId(revision)) return SoloRepairTestSourceScan.Unknown("invalid-revision");

        try
        {
            var root = workspace.ExecutionDirectory;
            var checkout = Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("solo-repair-test-sources"),
                Guid.NewGuid().ToString("N"));
            var added = GitCli.Run(root, "-c", "core.sparseCheckout=false", "worktree", "add", "--detach", "--quiet", checkout, revision);
            try
            {
                if (!added.Succeeded || added.DrainTimedOut)
                    return SoloRepairTestSourceScan.Unknown($"checkout-unavailable:exit={added.ExitCode}");
                var head = GitCli.Run(checkout, "rev-parse", "HEAD");
                if (!head.Succeeded || head.DrainTimedOut || !head.Output.Trim().Equals(revision, StringComparison.OrdinalIgnoreCase))
                    return SoloRepairTestSourceScan.Unknown("checkout-revision-unverified");
                var status = GitCli.Run(checkout, "status", "--porcelain=v1", "--untracked-files=all");
                if (!status.Succeeded || status.DrainTimedOut || status.Output.Length != 0)
                    return SoloRepairTestSourceScan.Unknown("checkout-cleanliness-unverified");
                var roots = LaneTestSourceRootResolver.Resolve(checkout)
                    .Where(root => Directory.Exists(Path.Combine(checkout, root))).ToArray();
                if (roots.Length == 0)
                    return SoloRepairTestSourceScan.Unknown("test-source-roots-unavailable");

                using var contentCache = FocusedEvidenceParsedRootCache.UseContentKeyedRoot(checkout);
                return ReadSourceCoverage(checkout, roots);
            }
            finally
            {
                // A drain fault can occur after git registers the worktree.
                if (added.Succeeded || Directory.Exists(checkout))
                {
                    var removed = GitCli.Run(root, "worktree", "remove", "--force", checkout);
                    if (!removed.Succeeded || removed.DrainTimedOut)
                        throw new InvalidOperationException($"Test source checkout cleanup failed: exit={removed.ExitCode}, path={checkout}");
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or TimeoutException)
        {
            return SoloRepairTestSourceScan.Unknown(error.Message);
        }
    }

    private static SoloRepairTestSourceScan ReadSourceCoverage(string checkout, IReadOnlyList<string> roots)
    {
        var sources = AcceptanceTestClassSourceScanner.ScanSources(checkout, includeAncestorSources: false);
        var discovered = sources.Select(source => source.FullName).ToHashSet(StringComparer.Ordinal);
        var conditionalNames = new HashSet<string>(StringComparer.Ordinal);
        var omitted = new List<TypeDeclarationSyntax>();
        foreach (var file in LaneTestSourceRootResolver.SourceFiles(checkout, roots))
        {
            var syntax = CSharpSourceFileRootReader.Read(file);
            var declarations = syntax.DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Where(type => type is ClassDeclarationSyntax ||
                    type is RecordDeclarationSyntax record && !record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword))
                .ToArray();
            // Test discovery omits records and can miss classes whose test attribute depends on a hidden global using.
            omitted.AddRange(declarations.Where(type => type is RecordDeclarationSyntax || !discovered.Contains(SourceClassName(type))));

            if (!syntax.ContainsDirectives) continue;
            var inactive = syntax.DescendantTrivia().Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)).ToArray();
            if (inactive.Length == 0) continue;

            // Default parse symbols can also hide the class or method declaration itself.
            conditionalNames.UnionWith(declarations.Select(type => type.Identifier.ValueText));
            conditionalNames.UnionWith(inactive.SelectMany(trivia => SyntaxFactory.ParseTokens(trivia.ToFullString()))
                .Where(token => token.IsKind(SyntaxKind.IdentifierToken)).Select(token => token.ValueText));
        }

        return new(true, sources, roots)
        {
            ConditionalClassNames = conditionalNames,
            OmittedDeclarations = omitted.ToLookup(SourceClassName, StringComparer.Ordinal)
        };
    }

    private static string SourceClassName(TypeDeclarationSyntax type)
    {
        var namespaces = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse().Select(node => node.Name.ToString());
        var containingTypes = type.Ancestors().OfType<TypeDeclarationSyntax>()
            .Reverse().Select(node => node.Identifier.ValueText);
        return string.Join('.', namespaces.Append(string.Join('+', containingTypes.Append(type.Identifier.ValueText))));
    }
}

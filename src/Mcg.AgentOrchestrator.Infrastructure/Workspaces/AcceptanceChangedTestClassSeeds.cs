using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceChangedTestClassSeeds(
    HashSet<string> WholeProjects,
    HashSet<string> MappedSources,
    Dictionary<string, HashSet<string>> DeclaredClassesByProject,
    HashSet<string> HelperOnlyProjects)
{
    internal static AcceptanceChangedTestClassSeeds Classify(string worktreePath,
        ImpactReplayChangedSourceRouting routing, IReadOnlyList<string> changedPaths,
        IReadOnlyList<AcceptanceWholeProjectCheck> targets,
        Func<AcceptanceWholeProjectCheck, AcceptanceWholeProjectCheckInventory> inventoryFor)
    {
        var wholeProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declaredClasses = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var helperOnlyProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in targets)
        {
            var projectPath = Path.GetFullPath(check.Project, worktreePath);
            var project = routing.TestProjects.FirstOrDefault(item =>
                item.Path.Equals(projectPath, StringComparison.OrdinalIgnoreCase));
            var directory = Path.GetDirectoryName(projectPath)! + Path.DirectorySeparatorChar;
            HashSet<string>? inventory = null;
            AcceptanceChangedTestFileBoundary? boundary = null;
            foreach (var path in changedPaths)
            {
                var inDirectory = path.StartsWith(directory, StringComparison.OrdinalIgnoreCase);
                var inSources = project?.Sources.Contains(path, StringComparer.OrdinalIgnoreCase) == true;
                if (!inDirectory && !inSources) continue;

                var (classes, declaresNonClassType) = inDirectory && inSources && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    ? ReadDeclaredTypes(path) : (Array.Empty<string>(), false);
                if (classes.Length > 0)
                {
                    mappedSources.Add(Path.GetRelativePath(worktreePath, path));
                    inventory ??= inventoryFor(check).Classes.Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
                    var present = classes.Where(inventory.Contains).ToArray();
                    if (present.Length > 0)
                    {
                        if (!declaredClasses.TryGetValue(check.Project, out var names))
                            declaredClasses.Add(check.Project, names = new(StringComparer.Ordinal));
                        names.UnionWith(present);
                    }
                    else
                    {
                        helperOnlyProjects.Add(check.Project);
                    }
                    continue;
                }

                if (declaresNonClassType)
                {
                    mappedSources.Add(Path.GetRelativePath(worktreePath, path));
                    helperOnlyProjects.Add(check.Project);
                    continue;
                }

                if (inDirectory && !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    (boundary ??= AcceptanceChangedTestFileBoundary.Read(projectPath)).IsBounded(path))
                    continue;

                wholeProjects.Add(check.Project);
            }
        }

        return new(wholeProjects, mappedSources, declaredClasses, helperOnlyProjects);
    }

    private static (string[] Classes, bool DeclaresNonClassType) ReadDeclaredTypes(string path)
    {
        try
        {
            var root = CSharpSourceFileRootReader.Read(path);
            if (HasUnboundedError(root))
                return ([], false);

            var types = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToArray();
            var classes = types.OfType<ClassDeclarationSyntax>().Select(ImpactReplayTestSourceIndex.ClassName).ToArray();
            var declaresNonClassType = types.Any(type => type is RecordDeclarationSyntax or StructDeclarationSyntax
                or InterfaceDeclarationSyntax or EnumDeclarationSyntax);
            return (classes, declaresNonClassType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], false);
        }
    }

    private static bool HasUnboundedError(CompilationUnitSyntax root)
    {
        var errors = root.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length == 0)
            return false;

        // A missing brace can change which declarations the parser assigns to an otherwise bounded body.
        if (root.DescendantTokens().Any(token => token.IsMissing &&
            token.Kind() is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken))
            return true;

        foreach (var error in errors)
        {
            var span = error.Location.SourceSpan;
            if (root.FindTrivia(span.Start).IsDirective ||
                root.FindToken(span.Start).Parent?.AncestorsAndSelf().OfType<BlockSyntax>()
                    .Any(block => BoundsError(block, span)) != true)
                return true;
        }

        return false;
    }

    private static bool BoundsError(BlockSyntax block, TextSpan span)
    {
        var start = block.OpenBraceToken.Span.End;
        var end = block.CloseBraceToken.SpanStart;
        if (span.Start < start || span.End > end || (span.IsEmpty && (span.Start == start || span.End == end)))
            return false;

        var eligible = block.Parent switch
        {
            MethodDeclarationSyntax method => method.Body == block,
            ConstructorDeclarationSyntax constructor => constructor.Body == block,
            AccessorDeclarationSyntax accessor => accessor.Body == block &&
                (accessor.Kind() is SyntaxKind.GetAccessorDeclaration or SyntaxKind.SetAccessorDeclaration or SyntaxKind.InitAccessorDeclaration) &&
                (accessor.Parent?.Parent is PropertyDeclarationSyntax or IndexerDeclarationSyntax),
            _ => false
        };
        return eligible && block.Ancestors().OfType<BaseTypeDeclarationSyntax>()
            .All(type => !type.OpenBraceToken.Span.IsEmpty && !type.CloseBraceToken.Span.IsEmpty);
    }
}

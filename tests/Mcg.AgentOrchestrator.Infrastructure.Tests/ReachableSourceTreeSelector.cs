using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class ReachableSourceTreeSelector
{
    internal static IReadOnlyList<SyntaxTree> Select(IReadOnlyList<SyntaxTree> trees)
    {
        var declarations = new Dictionary<string, HashSet<SyntaxTree>>();
        var callers = new Dictionary<string, HashSet<(SyntaxTree Tree, string Owner)>>();
        var selected = new HashSet<SyntaxTree>();
        var pending = new Queue<string>();
        var reached = new HashSet<string>();
        void AddUse(string key, SyntaxTree tree, string owner)
        {
            if (!callers.TryGetValue(key, out var uses))
                callers.Add(key, uses = []);
            uses.Add((tree, owner));
        }

        pending.Enqueue(nameof(Environment.SetEnvironmentVariable));
        pending.Enqueue(nameof(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable));
        pending.Enqueue(nameof(IsolatedDotnetRootFixture));

        foreach (var tree in trees)
        {
            var root = tree.GetCompilationUnitRoot();
            if (root.ContainsDiagnostics && tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ||
                root.AttributeLists.Count > 0 || root.Usings.Any(import => import.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)))
                selected.Add(tree);

            foreach (var node in root.DescendantNodes())
            {
                var declared = DeclarationName(node);
                if (declared.Length > 0)
                {
                    if (!declarations.TryGetValue(declared, out var matches))
                        declarations.Add(declared, matches = []);
                    matches.Add(tree);
                    if (node is BaseTypeDeclarationSyntax)
                        AddUse(declared, tree, OwnerName(node));
                    // Static initialization may run on the first use of any static
                    // member, including members declared in another partial.
                    var member = node is VariableDeclaratorSyntax ? node.Parent?.Parent as BaseFieldDeclarationSyntax
                        : node as MemberDeclarationSyntax;
                    if (member?.Parent is TypeDeclarationSyntax parent)
                    {
                        if (member.Modifiers.Any(SyntaxKind.StaticKeyword))
                            AddUse(parent.Identifier.ValueText, tree, declared);
                        else
                            // Derived tests can inherit a reached member without naming it.
                            AddUse(declared, tree, parent.Identifier.ValueText);
                    }
                    // Initializers reach both construction and direct reads via using static.
                    if (node is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax, Initializer: not null } or
                        PropertyDeclarationSyntax { Initializer: not null })
                        AddUse(declared, tree, OwnerName(node));
                }

                if (node is SimpleNameSyntax name)
                {
                    var owner = OwnerName(name);
                    AddUse(name.Identifier.ValueText, tree, owner);
                    if (name.Parent is AttributeSyntax or QualifiedNameSyntax { Parent: AttributeSyntax })
                        AddUse(name.Identifier.ValueText + "Attribute", tree, owner);
                }

                // Collection names can be constants or types, and definitions can supply
                // fixtures through inherited interfaces. Keep attribution on both sides.
                if (node is AttributeSyntax attribute)
                {
                    var attributeName = attribute.Name.GetLastToken().ValueText;
                    if (attributeName is "Collection" or "CollectionAttribute" or "CollectionDefinition" or "CollectionDefinitionAttribute")
                    {
                        selected.Add(tree);
                        pending.Enqueue(OwnerName(attribute));
                    }
                }

                // The scanner indexes target-typed construction under .ctor. There may
                // be no local type spelling (for example, a return or argument).
                if (node is ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax ||
                    node is LiteralExpressionSyntax literal && literal.Token.ValueText == LaneIsolatedRootScanner.RootVariable ||
                    node is InterpolatedStringTextSyntax part && part.TextToken.ValueText.Contains(LaneIsolatedRootScanner.RootVariable, StringComparison.Ordinal))
                {
                    selected.Add(tree);
                    pending.Enqueue(OwnerName(node));
                }

                // A folded string or an external const can supply the root key. Only
                // discard literal non-root values from the possible key names.
                if (node is VariableDeclaratorSyntax variable &&
                    (variable.Parent?.Parent is LocalDeclarationStatementSyntax { IsConst: true } ||
                     variable.Parent?.Parent is FieldDeclarationSyntax field && field.Modifiers.Any(SyntaxKind.ConstKeyword))
                    && (variable.Initializer?.Value is not LiteralExpressionSyntax value ||
                        value.Token.ValueText == LaneIsolatedRootScanner.RootVariable))
                {
                    selected.Add(tree);
                    pending.Enqueue(variable.Identifier.ValueText);
                }
            }
        }

        // Walk back to owners, never choosing one overload or namespace on a collision.
        while (pending.TryDequeue(out var key))
        {
            if (key.Length == 0 || !reached.Add(key) || !callers.TryGetValue(key, out var uses))
                continue;
            foreach (var (tree, owner) in uses)
            {
                selected.Add(tree);
                pending.Enqueue(owner);
            }
        }

        // Close over declarations separately: binding a helper does not make every
        // caller of every other member of that helper a root mutator.
        var dependencies = new Queue<SyntaxTree>(selected);
        var direct = new HashSet<SyntaxTree>(selected);
        while (dependencies.TryDequeue(out var tree))
        {
            // Declaration-only dependencies need signatures, attributes, aliases,
            // bases and constant values for binding. Their method bodies are not
            // caller sites unless the reverse walk already reached them.
            var includeBodies = direct.Contains(tree);
            foreach (var node in tree.GetRoot().DescendantNodes(node =>
                includeBodies || node is not (BlockSyntax or ArrowExpressionClauseSyntax)))
            {
                if (node is SimpleNameSyntax reference)
                {
                    var name = reference.Identifier.ValueText;
                    Include(name);
                    if (node.Parent is AttributeSyntax or QualifiedNameSyntax { Parent: AttributeSyntax })
                        Include(name + "Attribute");
                }
                else if (node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
                    Include(DeclarationName(node));
            }
        }
        return trees.Where(selected.Contains).ToArray();

        void Include(string name)
        {
            if (!declarations.Remove(name, out var matches))
                return;
            foreach (var match in matches)
                if (selected.Add(match)) dependencies.Enqueue(match);
        }
    }

    private static string OwnerName(SyntaxNode site)
    {
        foreach (var node in site.Ancestors())
        {
            if (node is MethodDeclarationSyntax method &&
                method.Identifier.ValueText is "Dispose" or "DisposeAsync" or "InitializeAsync")
                continue;
            if (node is BaseFieldDeclarationSyntax or ConstructorDeclarationSyntax or
                PropertyDeclarationSyntax { Initializer: not null } or IndexerDeclarationSyntax or
                OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax)
                continue;
            if (node is BaseNamespaceDeclarationSyntax)
                continue;
            if (node is MemberDeclarationSyntax or UsingDirectiveSyntax)
                return DeclarationName(node);
        }
        return string.Empty;
    }

    private static string DeclarationName(SyntaxNode node) => node switch
    {
        BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
        DelegateDeclarationSyntax declaration => declaration.Identifier.ValueText,
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        PropertyDeclarationSyntax property => property.Identifier.ValueText,
        EventDeclarationSyntax item => item.Identifier.ValueText,
        EnumMemberDeclarationSyntax member => member.Identifier.ValueText,
        VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } variable => variable.Identifier.ValueText,
        ParameterSyntax { Parent.Parent: RecordDeclarationSyntax } parameter => parameter.Identifier.ValueText,
        UsingDirectiveSyntax { Alias: { } alias } => alias.Name.Identifier.ValueText,
        _ => string.Empty
    };
}

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Parallel-safe: the repository scan uses the read-only source snapshot.
public sealed class TestOutputFolderWriteGuardTests
{
    [Fact]
    public void TestSourcesDoNotWriteIntoSharedTestOutputFolder()
    {
        var snapshot = RepositorySourceSnapshotCache.Get(VerifiedRepositoryRoot.Find());
        var offenders = new List<string>();
        foreach (var file in snapshot.EnumerateFiles("tests"))
        {
            var relativePath = Path.GetRelativePath(snapshot.Root, file).Replace('\\', '/');
            if (SourceGuardFileFilter.BuildOutput.Excludes(relativePath))
                continue;

            var source = snapshot.GetText(file);
            if (source.Contains("BaseDirectory", StringComparison.Ordinal) ||
                source.Contains("Location", StringComparison.Ordinal))
            {
                offenders.AddRange(FindOffenders(relativePath, snapshot.GetSyntaxTree(file).GetRoot()));
            }
        }

        Assert.True(offenders.Count == 0,
            "Test filesystem mutations must use a private directory." + Environment.NewLine +
            string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public void FinderReportsRemovedSharedOutputMarkerWrites()
    {
        string[] lines =
        [
            "var markerPath = Path.Combine(AppContext.BaseDirectory, \"Mcg.AgentOrchestrator.App.dll.git-head\");",
            "File.WriteAllText(markerPath, \"test-head\");",
            "File.Delete(markerPath);",
            "var app = typeof(X).Assembly.Location;",
            "var marker = app + \".git-head\";",
            "var alias = marker;",
            "File.Delete(",
            "    alias);",
            "File.WriteAllText(marker, \"staged-head\");",
            "var folder = new DirectoryInfo(Path.GetDirectoryName(app)!);",
            "folder.CreateSubdirectory(\"new\");",
            "var file = new FileInfo(marker);",
            "file.MoveTo(tempPath);",
            "File.Copy(destFileName: marker, sourceFileName: tempPath);",
            "using var stream = new FileStream(alias, FileMode.Open, FileAccess.ReadWrite);",
            "using var writer = new StreamWriter(alias);",
            "Directory.Move(tempFolder, folder.FullName);",
            "File.Replace(sourceFileName: tempFile, destinationFileName: marker, destinationBackupFileName: null);",
            "using var handle = File.OpenHandle(alias, mode: FileMode.OpenOrCreate);",
            "using var optionsStream = new FileStream(path: alias, options: new FileStreamOptions { Access = FileAccess.Write });",
            "var conditionalPath = AppContext.BaseDirectory;",
            "if (useTemp) conditionalPath = tempRoot;",
            "File.WriteAllText(Path.Combine(conditionalPath, \"x\"), \"x\");",
            "if (useTemp) conditionalPath = tempRoot;",
            "else File.Delete(conditionalPath);",
            "file.Replace(tempPath, null);",
            "var tempFileInfo = new FileInfo(tempPath);",
            "tempFileInfo.Replace(marker, null);",
            "var chosenPath = useTemp ? tempRoot : alias;",
            "File.Delete(chosenPath);",
            "Directory.CreateDirectory(tempRoot).MoveTo(conditionalPath);",
            "var shortCircuitPath = AppContext.BaseDirectory;",
            "if (useTemp && (shortCircuitPath = tempRoot) != null) { }",
            "File.Delete(shortCircuitPath);",
            "if (useTemp || (shortCircuitPath = tempRoot) != null) { }",
            "File.Delete(shortCircuitPath);",
            "var coalescedPath = AppContext.BaseDirectory;",
            "_ = overridePath ?? (coalescedPath = tempRoot);",
            "File.Delete(coalescedPath);",
            "File.Delete(Path.Combine(\"fixtures\", AppContext.BaseDirectory, \"x\"));",
            "File.Delete(Path.Combine(path3: \"x\", path1: \"fixtures\", path2: folder.FullName));",
            "var rootOverride = Directory.CreateTempSubdirectory().FullName;",
            "if (useTemp) rootOverride = \"relative\";",
            "File.Delete(Path.Combine(AppContext.BaseDirectory, rootOverride, \"x\"));",
            "File.Delete(Path.Combine(path3: \"x\", path2: AppContext.BaseDirectory, path1: Directory.CreateTempSubdirectory().FullName));",
            "var selectedRoot = overridePath ?? AppContext.BaseDirectory;",
            "File.Delete(Path.Combine(selectedRoot, \"x\"));",
            "var sharedEntries = Directory.EnumerateFiles(selectedRoot);",
            "foreach (var entry in sharedEntries) File.Move(entry, tempPath);",
            "foreach (var entry in Directory.GetFiles(AppContext.BaseDirectory).Concat(Directory.GetFiles(tempRoot))) File.Delete(entry);",
            "foreach (var entry in Directory.EnumerateDirectories(AppContext.BaseDirectory)) Directory.Delete(entry);",
            "foreach (var entry in folder.GetFiles()) entry.Delete();",
            "foreach (var entry in folder.EnumerateDirectories()) Directory.Delete(entry.FullName);",
            "var mayRemainShared = marker;",
            "foreach (var entry in Directory.GetFiles(tempRoot)) mayRemainShared = entry;",
            "File.Delete(mayRemainShared);",
            "foreach (var entry in sharedEntries.Where(p => p.EndsWith(\".tmp\"))) File.Delete(entry);",
            "var orderedFiles = sharedEntries.OrderBy(p => p.Length).ThenBy(p => p).Distinct().ToArray();",
            "File.Delete(orderedFiles[0]);",
            "var reversedEntries = folder.GetFiles().AsEnumerable().Skip(1).Take(5).Reverse().ToList();",
            "reversedEntries[0].Delete();",
            "File.Delete(sharedEntries.Where(p => p.EndsWith(\".tmp\")).First());",
            "File.Delete(sharedEntries.LastOrDefault());",
            "File.Delete(sharedEntries.Single());",
            "reversedEntries.ElementAt(0).Delete();",
        ];

        Assert.Equal(new[] { 2, 3, 7, 9, 11, 13, 14, 15, 16, 17, 18, 19, 20, 23, 25, 26, 28, 30, 31, 34, 36,
                39, 40, 41, 44, 45, 47, 49, 50, 51, 52, 53, 56, 57, 59, 61, 62, 63, 64, 65 }
            .Select(line => $"sample.cs:{line} ({lines[line - 1]})"), FindOffenders("sample.cs", lines));
    }

    [Fact]
    public void FinderIgnoresBaseDirectoryReadsAndTempRootWrites()
    {
        Assert.Empty(FindOffenders("sample.cs",
        [
            "var markerPath = Path.Combine(AppContext.BaseDirectory, \"Fixtures\", \"x\");",
            "File.ReadAllText(markerPath);",
            "using var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);",
            "File.Copy(typeof(X).Assembly.Location, Path.Combine(tempRoot, \"a.dll\"));",
            "File.WriteAllText(Path.Combine(tempRoot, Path.GetRelativePath(AppContext.BaseDirectory, markerPath)), \"x\");",
            "MetadataReference.CreateFromFile(typeof(object).Assembly.Location);",
            "var escaped = AppContext.BaseDirectory.Replace(\"'\", \"''\");",
            "var escapedName = new FileInfo(markerPath).FullName.Replace(\"'\", \"''\");",
            "// File.Delete(markerPath);",
            "var example = \"File.Delete(markerPath);\";",
            "if (useTemp) markerPath = tempRoot;",
            "else markerPath = otherTempRoot;",
            "File.WriteAllText(markerPath, \"x\");",
            "markerPath = AppContext.BaseDirectory;",
            "markerPath = CreateTempDirectory();",
            "File.WriteAllText(markerPath, \"x\");",
            "markerPath = AppContext.BaseDirectory;",
            "if ((markerPath = tempRoot) != null && useTemp) { }",
            "File.Delete(markerPath);",
            "markerPath = AppContext.BaseDirectory;",
            "if (useTemp && (markerPath = tempRoot) != null) File.Delete(markerPath);",
            "markerPath = AppContext.BaseDirectory;",
            "if (!(useTemp || (markerPath = tempRoot) == null)) File.Delete(markerPath);",
            "File.Delete(Path.Combine(\"fixtures\", AppContext.BaseDirectory, Directory.CreateTempSubdirectory().FullName, \"x\"));",
            "File.Delete(Path.Combine(\"fixtures\", AppContext.BaseDirectory, Path.GetTempPath(), \"x\"));",
            "var rootedTemp = Directory.CreateTempSubdirectory().FullName;",
            "File.Delete(Path.Combine(path3: rootedTemp, path1: \"fixtures\", path4: \"x\", path2: AppContext.BaseDirectory));",
            "File.Delete(Path.Combine(AppContext.BaseDirectory, \"/private/x\"));",
            "var selectedRoot = overridePath ?? rootedTemp;",
            "foreach (var entry in Directory.GetFiles(selectedRoot)) File.Delete(entry);",
            "foreach (var entry in Directory.EnumerateFiles(AppContext.BaseDirectory)) File.Copy(entry, tempPath);",
            "foreach (var entry in Directory.EnumerateFiles(tempRoot)) File.Move(entry, tempPath);",
            "foreach (var entry in new DirectoryInfo(tempRoot).GetFileSystemInfos()) entry.Delete();",
            "var filteredTempFiles = Directory.GetFiles(rootedTemp).Where(p => p.EndsWith(\".tmp\")).ToArray();",
            "foreach (var entry in filteredTempFiles) File.Delete(entry);",
            "File.Delete(filteredTempFiles[0]);",
            "File.Delete(filteredTempFiles.First());",
            "new DirectoryInfo(rootedTemp).GetFiles().ToList().ElementAt(0).Delete();",
            "File.Copy(Directory.EnumerateFiles(AppContext.BaseDirectory).Where(p => p.EndsWith(\".tmp\")).First(), tempPath);",
        ]));
    }

    internal static IEnumerable<string> FindOffenders(string relativePath, IReadOnlyList<string> lines) =>
        FindOffenders(relativePath, CSharpSyntaxTree.ParseText(string.Join('\n', lines)).GetRoot());

    private static IEnumerable<string> FindOffenders(string relativePath, SyntaxNode root)
    {
        var finder = new MutationFinder();
        finder.Visit(root);
        var text = root.SyntaxTree.GetText();
        foreach (var offender in finder.Offenders.OrderBy(node => node.SpanStart))
        {
            var line = text.Lines.GetLineFromPosition(offender.SpanStart);
            yield return $"{relativePath}:{line.LineNumber + 1} ({line.ToString().Trim()})";
        }
    }

    [Flags]
    private enum Origin { Other = 0, SharedPath = 1, Assembly = 2, FileSystemInfo = 4, RootedPath = 8, DirectoryEntries = 16 }

    private sealed class MutationFinder : CSharpSyntaxWalker
    {
        private const Origin PathOrigins = Origin.SharedPath | Origin.RootedPath;
        private Dictionary<string, Origin> aliases = new(StringComparer.Ordinal);
        internal List<ExpressionSyntax> Offenders { get; } = [];

        public override void Visit(SyntaxNode? node)
        {
            if (node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or
                LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
            {
                var enclosing = aliases;
                aliases = new(enclosing, StringComparer.Ordinal);
                base.Visit(node);
                aliases = enclosing;
                return;
            }

            base.Visit(node);
        }

        public override void VisitVariableDeclarator(VariableDeclaratorSyntax node)
        {
            base.VisitVariableDeclarator(node);
            aliases[node.Identifier.ValueText] = OriginOf(node.Initializer?.Value);
        }

        public override void VisitForEachStatement(ForEachStatementSyntax node)
        {
            Visit(node.Expression);
            var entry = DirectoryEntryOrigin(node.Expression);
            var beforeBody = aliases;
            var name = node.Identifier.ValueText;
            aliases = new(beforeBody, StringComparer.Ordinal)
            {
                [name] = entry,
            };

            Visit(node.Statement);
            aliases.Remove(name);
            // Enumeration can be empty, so assignments in the body may never run.
            aliases = MergeOrigins(beforeBody, aliases);
        }

        public override void VisitParameter(ParameterSyntax node)
        {
            aliases[node.Identifier.ValueText] = NameOf(node.Type) switch
            {
                "Assembly" => Origin.Assembly,
                "FileInfo" or "DirectoryInfo" or "FileSystemInfo" => Origin.FileSystemInfo,
                _ => Origin.Other,
            };
            base.VisitParameter(node);
        }

        public override void VisitIfStatement(IfStatementSyntax node)
        {
            var (whenTrue, whenFalse) = VisitCondition(node.Condition);
            aliases = whenTrue;
            Visit(node.Statement);
            var afterTrue = aliases;

            aliases = whenFalse;
            Visit(node.Else?.Statement);
            MergeOrigins(aliases, afterTrue);
        }

        public override void VisitBinaryExpression(BinaryExpressionSyntax node)
        {
            switch (node.Kind())
            {
                case SyntaxKind.LogicalAndExpression:
                case SyntaxKind.LogicalOrExpression:
                    var (whenTrue, whenFalse) = VisitCondition(node);
                    aliases = MergeOrigins(whenTrue, whenFalse);
                    break;
                case SyntaxKind.CoalesceExpression:
                    Visit(node.Left);
                    var skippedRight = new Dictionary<string, Origin>(aliases, StringComparer.Ordinal);
                    Visit(node.Right);
                    MergeOrigins(aliases, skippedRight);
                    break;
                default:
                    base.VisitBinaryExpression(node);
                    break;
            }
        }

        private (Dictionary<string, Origin> WhenTrue, Dictionary<string, Origin> WhenFalse)
            VisitCondition(ExpressionSyntax condition)
        {
            switch (condition)
            {
                case ParenthesizedExpressionSyntax parentheses:
                    return VisitCondition(parentheses.Expression);
                case PrefixUnaryExpressionSyntax negation when negation.IsKind(SyntaxKind.LogicalNotExpression):
                    var (whenTrue, whenFalse) = VisitCondition(negation.Operand);
                    return (whenFalse, whenTrue);
                case BinaryExpressionSyntax binary when binary.Kind() is
                    SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression:
                    var (leftTrue, leftFalse) = VisitCondition(binary.Left);
                    var isAnd = binary.IsKind(SyntaxKind.LogicalAndExpression);
                    aliases = isAnd ? leftTrue : leftFalse;
                    var (rightTrue, rightFalse) = VisitCondition(binary.Right);
                    return isAnd
                        ? (rightTrue, MergeOrigins(leftFalse, rightFalse))
                        : (MergeOrigins(leftTrue, rightTrue), rightFalse);
                default:
                    Visit(condition);
                    return (aliases, new(aliases, StringComparer.Ordinal));
            }
        }

        private static Dictionary<string, Origin> MergeOrigins(
            Dictionary<string, Origin> target, Dictionary<string, Origin> other)
        {
            foreach (var (name, origin) in other)
                target[name] = MergePossibleOrigins(target.GetValueOrDefault(name), origin);
            return target;
        }

        // Keep possible origins from either path. Rootedness must hold on both paths.
        private static Origin MergePossibleOrigins(Origin first, Origin second) =>
            ((first | second) & ~Origin.RootedPath) | (first & second & Origin.RootedPath);

        public override void VisitAssignmentExpression(AssignmentExpressionSyntax node)
        {
            base.VisitAssignmentExpression(node);
            if (node.Left is IdentifierNameSyntax id && node.IsKind(SyntaxKind.SimpleAssignmentExpression))
                aliases[id.Identifier.ValueText] = OriginOf(node.Right);
        }

        public override void VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (node.Expression is MemberAccessExpressionSyntax member &&
                MutatesSharedPath(member.Expression, member.Name.Identifier.ValueText, node.ArgumentList.Arguments))
            {
                Offenders.Add(node);
            }

            base.VisitInvocationExpression(node);
        }

        public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            var args = node.ArgumentList?.Arguments ?? default;
            var type = NameOf(node.Type);
            if (IsShared(Argument(args, 0, "path")) &&
                (type == "StreamWriter" || type == "FileStream" && OpensForWrite(args, 1)))
            {
                Offenders.Add(node);
            }

            base.VisitObjectCreationExpression(node);
        }

        private bool MutatesSharedPath(ExpressionSyntax receiver, string method, SeparatedSyntaxList<ArgumentSyntax> args)
        {
            var destination = IsShared(Argument(args, 1, "destFileName", "destDirName"));
            return NameOf(receiver) switch
            {
                "File" or "Directory" when method == "Move" =>
                    IsShared(Argument(args, 0, "sourceFileName", "sourceDirName")) || destination,
                "File" when method == "Copy" => destination,
                "File" when method == "Replace" =>
                    IsShared(Argument(args, 0, "sourceFileName")) ||
                    IsShared(Argument(args, 1, "destinationFileName")) ||
                    IsShared(Argument(args, 2, "destinationBackupFileName")),
                "File" when method is "Open" or "OpenHandle" =>
                    IsShared(Argument(args, 0, "path")) && OpensForWrite(args, 1, method == "Open"),
                "File" when IsFileWriter(method) => IsShared(Argument(args, 0, "path")),
                "Directory" when method is "CreateDirectory" or "CreateSymbolicLink" or "Delete" =>
                    IsShared(Argument(args, 0, "path")),
                _ when OriginOf(receiver).HasFlag(Origin.FileSystemInfo) => method switch
                {
                    "CopyTo" => IsShared(Argument(args, 0, "destFileName")),
                    "MoveTo" => IsShared(receiver) || IsShared(Argument(args, 0, "destFileName", "destDirName")),
                    "Replace" => IsShared(receiver) || IsShared(Argument(args, 0, "destinationFileName")) ||
                        IsShared(Argument(args, 1, "destinationBackupFileName")),
                    "Open" => IsShared(receiver) && OpensForWrite(args, 0),
                    "AppendText" or "Create" or "CreateSubdirectory" or "CreateText" or
                        "CreateAsSymbolicLink" or "Delete" or "OpenWrite" => IsShared(receiver),
                    _ => false,
                },
                _ => false,
            };
        }

        private static bool IsFileWriter(string method) =>
            method.StartsWith("WriteAll", StringComparison.Ordinal) ||
            method.StartsWith("AppendAll", StringComparison.Ordinal) ||
            method.StartsWith("SetCreationTime", StringComparison.Ordinal) ||
            method.StartsWith("SetLastAccessTime", StringComparison.Ordinal) ||
            method.StartsWith("SetLastWriteTime", StringComparison.Ordinal) ||
            method is "AppendText" or "Create" or "CreateSymbolicLink" or "CreateText" or
                "Delete" or "OpenWrite" or "SetAttributes" or "SetUnixFileMode";

        private static bool OpensForWrite(SeparatedSyntaxList<ArgumentSyntax> args, int modeIndex, bool writableByDefault = true)
        {
            var mode = Argument(args, modeIndex, "mode", "options");
            var access = NameOf(Argument(args, modeIndex + 1, "access"));
            if (mode is ObjectCreationExpressionSyntax { Initializer: { } options } creation &&
                NameOf(creation.Type) == "FileStreamOptions")
            {
                mode = OptionValue(options, "Mode");
                access = NameOf(OptionValue(options, "Access")) ?? "Read";
            }

            return NameOf(mode) is "Create" or "CreateNew" or "Append" or "OpenOrCreate" or "Truncate" ||
                access is "Write" or "ReadWrite" || access is null && writableByDefault && NameOf(mode) == "Open";
        }

        private static ExpressionSyntax? OptionValue(InitializerExpressionSyntax options, string name) =>
            options.Expressions.OfType<AssignmentExpressionSyntax>().FirstOrDefault(option => NameOf(option.Left) == name)?.Right;

        private bool IsShared(ExpressionSyntax? expression) => OriginOf(expression).HasFlag(Origin.SharedPath);

        private Origin OriginOf(ExpressionSyntax? expression) => expression switch
        {
            IdentifierNameSyntax id => aliases.GetValueOrDefault(id.Identifier.ValueText),
            ParenthesizedExpressionSyntax parenthesized => OriginOf(parenthesized.Expression),
            ConditionalExpressionSyntax conditional =>
                MergePossibleOrigins(OriginOf(conditional.WhenTrue), OriginOf(conditional.WhenFalse)),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.CoalesceExpression) =>
                MergePossibleOrigins(OriginOf(binary.Left), OriginOf(binary.Right)),
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) &&
                Path.IsPathRooted(literal.Token.ValueText) => Origin.RootedPath,
            PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression) =>
                OriginOf(postfix.Operand),
            MemberAccessExpressionSyntax member => MemberOrigin(member.Expression, member.Name.Identifier.ValueText),
            ConditionalAccessExpressionSyntax { WhenNotNull: MemberBindingExpressionSyntax member } conditional =>
                MemberOrigin(conditional.Expression, member.Name.Identifier.ValueText),
            ElementAccessExpressionSyntax element => DirectoryEntryOrigin(element.Expression),
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } invocation =>
                InvocationOrigin(member, invocation.ArgumentList.Arguments),
            ObjectCreationExpressionSyntax creation when NameOf(creation.Type) is "DirectoryInfo" or "FileInfo" =>
                Origin.FileSystemInfo | (OriginOf(Argument(creation.ArgumentList?.Arguments ?? default,
                    0, "path", "fileName")) & Origin.SharedPath),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) =>
                OriginOf(binary.Left) & PathOrigins,
            InterpolatedStringExpressionSyntax { Contents: [InterpolationSyntax interpolation, ..] } =>
                OriginOf(interpolation.Expression) & PathOrigins,
            _ => Origin.Other,
        };

        private Origin MemberOrigin(ExpressionSyntax receiver, string member) => member switch
        {
            "BaseDirectory" when NameOf(receiver) == "AppContext" => PathOrigins,
            "Assembly" => Origin.Assembly,
            "Location" when OriginOf(receiver).HasFlag(Origin.Assembly) => PathOrigins,
            "Directory" => OriginOf(receiver),
            "DirectoryName" or "FullName" => FileSystemPathOrigin(OriginOf(receiver)),
            _ => Origin.Other,
        };

        private static Origin FileSystemPathOrigin(Origin origin) =>
            (origin & Origin.SharedPath) | (origin.HasFlag(Origin.FileSystemInfo) ? Origin.RootedPath : Origin.Other);

        private Origin InvocationOrigin(MemberAccessExpressionSyntax member, SeparatedSyntaxList<ArgumentSyntax> args)
        {
            var receiver = member.Expression;
            var method = member.Name.Identifier.ValueText;
            if (method == "Concat")
            {
                var origins = MergePossibleOrigins(OriginOf(receiver), OriginOf(Argument(args, 0, "second")));
                return origins.HasFlag(Origin.DirectoryEntries) ? origins : Origin.Other;
            }

            if (method is "Where" or "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending" or
                "Distinct" or "ToArray" or "ToList" or "Skip" or "Take" or "Reverse" or "AsEnumerable")
            {
                var origin = OriginOf(receiver);
                return origin.HasFlag(Origin.DirectoryEntries) ? origin : Origin.Other;
            }

            if (method is "First" or "FirstOrDefault" or "Single" or "SingleOrDefault" or "Last" or "LastOrDefault" or
                "ElementAt" or "ElementAtOrDefault")
            {
                return DirectoryEntryOrigin(receiver);
            }

            return NameOf(receiver) switch
            {
                "Path" when method == "Combine" => CombineOrigin(args),
                "Path" when method == "GetTempPath" => Origin.RootedPath,
                "Path" when method is "Join" or "GetDirectoryName" or
                    "GetFullPath" or "ChangeExtension" or "TrimEndingDirectorySeparator" =>
                    OriginOf(Argument(args, 0, "path1", "path")),
                "Directory" when method == "CreateDirectory" =>
                    Origin.FileSystemInfo | (OriginOf(Argument(args, 0, "path")) & Origin.SharedPath),
                "Directory" when method == "CreateTempSubdirectory" => Origin.FileSystemInfo,
                "Directory" when EnumeratesFilesOrDirectories(method) ||
                    method is "GetFileSystemEntries" or "EnumerateFileSystemEntries" =>
                    Origin.DirectoryEntries | (OriginOf(Argument(args, 0, "path")) & PathOrigins),
                "Assembly" when method is "GetEntryAssembly" or "GetExecutingAssembly" or
                    "GetCallingAssembly" or "GetAssembly" or "Load" or "LoadFrom" or "LoadFile" => Origin.Assembly,
                _ when EnumeratesFilesOrDirectories(method) ||
                    method is "GetFileSystemInfos" or "EnumerateFileSystemInfos" => DirectoryInfoEntries(receiver),
                _ => Origin.Other,
            };
        }

        private Origin DirectoryEntryOrigin(ExpressionSyntax collection)
        {
            var origin = OriginOf(collection);
            return origin.HasFlag(Origin.DirectoryEntries) ? origin & ~Origin.DirectoryEntries : Origin.Other;
        }

        private Origin DirectoryInfoEntries(ExpressionSyntax receiver)
        {
            var origin = OriginOf(receiver);
            return origin.HasFlag(Origin.FileSystemInfo) ? origin | Origin.DirectoryEntries : Origin.Other;
        }

        private static bool EnumeratesFilesOrDirectories(string method) =>
            method is "EnumerateFiles" or "GetFiles" or "EnumerateDirectories" or "GetDirectories";

        private Origin CombineOrigin(SeparatedSyntaxList<ArgumentSyntax> args)
        {
            var combined = Origin.Other;
            var hasNamedArguments = args.Any(arg => arg.NameColon is not null);
            for (var index = 0; index < args.Count; index++)
            {
                var expression = hasNamedArguments ? Argument(args, index, $"path{index + 1}") : args[index].Expression;
                var component = OriginOf(expression) & PathOrigins;
                // Combine discards earlier components when this argument starts a rooted path.
                combined = component.HasFlag(Origin.RootedPath) ? component : combined | component;
            }

            return combined;
        }

        private static ExpressionSyntax? Argument(SeparatedSyntaxList<ArgumentSyntax> args, int index, params string[] names) =>
            args.FirstOrDefault(arg => arg.NameColon is { } name && names.Contains(name.Name.Identifier.ValueText))?.Expression
            ?? (index < args.Count && args[index].NameColon is null ? args[index].Expression : null);

        private static string? NameOf(SyntaxNode? node) => node switch
        {
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax qualified => qualified.Name.Identifier.ValueText,
            NullableTypeSyntax nullable => NameOf(nullable.ElementType),
            _ => null,
        };
    }
}

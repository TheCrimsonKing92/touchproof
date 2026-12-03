// Parallel-safe: reads repository test sources and writes only to private temporary trees.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class StorageRetentionRootedWriterSourceGuardTests
{
    private const string FixtureRun = "fixture.Run";
    private const string MaintenanceRun = "StorageRetentionMaintenance.Run";
    private const string RootedSweep = "FixtureRootedStorageHealthWriter.RunRetentionSweep";

    private static readonly string[] MigratedClasses =
    [
        nameof(StorageRetentionGoalJournalCompressionTests),
        nameof(StorageRetentionTerminalGoalAttemptTests),
        nameof(StorageRetentionOwnerlessAttemptTests),
        nameof(StorageRetentionAttemptRecordReaderParityTests),
        nameof(StorageRetentionOperatorLogTests),
        nameof(StorageRetentionProtectedAttemptKeepControlTests),
        nameof(StorageRetentionProtectedAttemptReclaimTests),
        nameof(StorageRetentionAttemptOwnershipParityTests),
    ];

    private static readonly Exemption[] Exemptions =
    [
        new("StorageRetentionExplicitMtpRootNegativeControlTests.cs",
            "WorkspaceRun_ExplicitMtpRoot_LeavesLocalAppDataSentinelTreeUntouched", MaintenanceRun,
            "Exercises the explicit MTP root on the workspace overload, which has no writer parameter."),
        new("HostSharedCacheOwnershipTests.cs", "RunWithSeededCaches", MaintenanceRun,
            "Uses a writer with an empty entry list, so it measures no external roots."),
        new("StorageHealthSnapshotWriterTests.cs", "Run", MaintenanceRun,
            "The writer is under test. Callers supply fixture entries or inject a measurement fault."),
    ];

    private static readonly Lazy<Sweep[]> RepositorySweeps = new(() => DiscoverSweeps(RepositoryTestsDirectory()));

    [Fact]
    public void StorageRetentionSources_UseRootedWriters()
    {
        var scanRoot = RepositoryTestsDirectory();
        foreach (var requiredClass in MigratedClasses.Append(nameof(StorageRetentionRootedWriterSourceGuardTests)))
            Assert.True(File.Exists(Path.Combine(scanRoot, RetentionSourcePath(requiredClass + ".cs"))), requiredClass);

        var sweeps = RepositorySweeps.Value;
        var unrooted = sweeps.Where(sweep => !sweep.Rooted).ToArray();
        var violations = unrooted.Where(sweep => !Exemptions.Any(exemption => exemption.Matches(sweep, scanRoot)))
            .Select(DescribeUnrootedSweep)
            .ToList();
        foreach (var exemption in Exemptions)
        {
            var matches = unrooted.Count(sweep => exemption.Matches(sweep, scanRoot));
            if (matches != 1)
                violations.Add($"{exemption.File} {exemption.Member} {exemption.Family}: expected one exempt sweep, found {matches}. {exemption.Reason}");
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        Assert.Contains(sweeps, sweep => sweep.File == RetentionSourcePath("FixtureRootedStorageHealthWriter.cs") &&
            sweep is { Member: "RunRetentionSweep", Family: MaintenanceRun, Rooted: true });
        Assert.Contains(sweeps, sweep => sweep.File == RetentionSourcePath("StorageHealthSnapshotHeldEvidenceTests.cs") &&
            sweep is { Family: FixtureRun, Rooted: true });
        var migratedFiles = MigratedClasses.Select(name => RetentionSourcePath(name + ".cs")).ToArray();
        var migrated = sweeps.Where(sweep => migratedFiles.Contains(sweep.File)).ToArray();
        foreach (var file in migratedFiles)
            Assert.Contains(migrated, sweep => sweep.File == file && sweep.Rooted);
        Assert.True(migrated.Length >= 19, $"Expected at least 19 migrated sweeps, found {migrated.Length}.");
    }

    [Fact]
    public void DiscoverSweeps_RealTree_IncludesRootedMaintenanceCallers()
    {
        foreach (var caller in new[] { nameof(RetentionReclaimFixture), "RetentionSweepPassCostTests", "RetentionSweepResumeTests" })
        {
            var file = InfrastructureSourcePath(caller + ".cs");
            Assert.Contains(RepositorySweeps.Value, sweep => sweep.File == file &&
                sweep is { Member: "Run", Family: MaintenanceRun, Rooted: true });
        }
    }

    [Fact]
    public void DiscoveredMaintenanceSweep_WithoutWriter_IsReported()
    {
        var rootedSweeps = RepositorySweeps.Value.Where(sweep => sweep.Rooted && sweep.Family == MaintenanceRun).ToArray();
        Assert.NotEmpty(rootedSweeps);
        foreach (var original in rootedSweeps)
        {
            var call = original.Call;
            var arguments = call.ArgumentList.Arguments;
            var writer = Assert.Single(arguments,
                argument => argument.NameColon?.Name.Identifier.ValueText == "storageHealthSnapshotWriter");
            var withoutWriter = call.SyntaxTree.GetRoot().ReplaceNode(call, call.WithArgumentList(
                call.ArgumentList.WithArguments(arguments.Remove(writer))));
            var mutated = FindSweeps(withoutWriter.ToFullString(), original.File);
            Assert.Contains(mutated, sweep => sweep is { Family: MaintenanceRun, Rooted: false } &&
                sweep.Line == original.Line && sweep.Call.SpanStart == call.SpanStart);
        }
    }

    [Fact]
    public void DiscoverSweeps_TemporaryTree_ReportsOnlyUnrootedCallAtItsLine()
    {
        const string unrooted = """
            class Unrooted
            {
                void Sweep()
                {
                    StorageRetentionMaintenance
                        .Run(logs, state, execution, goals, now);
                }
            }
            """;
        const string rooted = """
            class Rooted
            {
                void Sweep() => StorageRetentionMaintenance.Run(
                    fixture.LogDirectory, fixture.OrchestratorDirectory, fixture.ExecutionDirectory, goals, now,
                    storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer);
            }
            """;
        WithSourceTree(scanRoot =>
        {
            var scenarios = Directory.CreateDirectory(Path.Combine(scanRoot, "OtherProject", "Scenarios")).FullName;
            File.WriteAllText(Path.Combine(scenarios, "Unrooted.cs"), unrooted);
            File.WriteAllText(Path.Combine(scenarios, "Rooted.cs"), rooted);
            foreach (var output in new[] { "bin", "obj" })
            {
                var generated = Directory.CreateDirectory(Path.Combine(scenarios, output, "Generated")).FullName;
                File.WriteAllText(Path.Combine(generated, "Unrooted.cs"), unrooted);
            }

            var sweeps = DiscoverSweeps(scanRoot);
            var violation = Assert.Single(sweeps, sweep => !sweep.Rooted);
            Assert.Equal("OtherProject/Scenarios/Unrooted.cs:5 Sweep StorageRetentionMaintenance.Run: requires a fixture-rooted writer.",
                DescribeUnrootedSweep(violation));
            Assert.Contains(sweeps, sweep => sweep is
                { File: "OtherProject/Scenarios/Rooted.cs", Family: MaintenanceRun, Rooted: true });
        });
    }

    [Fact]
    public void DiscoverSweeps_FixtureCalls_RequireResolvedRetentionWrapper()
    {
        WithSourceTree(scanRoot =>
        {
            var wrappers = Directory.CreateDirectory(Path.Combine(scanRoot, "Wrappers")).FullName;
            File.WriteAllText(Path.Combine(wrappers, "Wrapper.cs"), """
                namespace Retention
                {
                    class Wrapper
                    {
                        public void Run() => SweepDelegate.Sweep();
                    }
                }
                namespace Unrelated
                {
                    class Wrapper
                    {
                        public void Run() { }
                    }
                }
                """);
            File.WriteAllText(Path.Combine(wrappers, "SweepDelegate.cs"), """
                namespace Retention;
                static class SweepDelegate
                {
                    public static void Sweep() => StorageRetentionMaintenance.Run(logs, state, execution, goals, now);
                }
                """);
            File.WriteAllText(Path.Combine(wrappers, "DerivedWrappers.cs"), """
                namespace Retention;
                class DerivedWrapper : Wrapper { }
                class HidingWrapper : Wrapper
                {
                    public new void Run() { }
                }
                """);
            File.WriteAllText(Path.Combine(scanRoot, "Calls.cs"), """
                class Calls
                {
                    void RetentionCall(Retention.Wrapper fixture) => fixture.Run();
                    void InheritedCall(Retention.DerivedWrapper fixture) => fixture.Run();
                    void HiddenCall(Retention.HidingWrapper fixture) => fixture.Run();
                    void UnrelatedCall(Unrelated.Wrapper fixture) => fixture.Run();
                    void UnresolvedCall() => fixture.Run();
                    void MissingForeignFixture(Unrelated.RetentionReclaimFixture fixture) => fixture.Run();
                }
                """);

            var sweeps = DiscoverSweeps(scanRoot).Where(sweep => sweep.Family == FixtureRun);
            Assert.Collection(sweeps,
                sweep => Assert.Equal(("Calls.cs", 3, "RetentionCall", false), (sweep.File, sweep.Line, sweep.Member, sweep.Rooted)),
                sweep => Assert.Equal(("Calls.cs", 4, "InheritedCall", false), (sweep.File, sweep.Line, sweep.Member, sweep.Rooted)));
        });
    }

    [Theory]
    [InlineData("var fixture = new RetentionReclaimFixture(); fixture.Run(null, goal);", FixtureRun)]
    [InlineData("StorageRetentionMaintenance.Run(a, b, c, goals, now);", MaintenanceRun)]
    [InlineData("StorageRetentionMaintenance\n .Run(a, b, c, goals, now);", MaintenanceRun)]
    [InlineData("StorageRetentionMaintenance.Run(a, b, c, goals, now, storageHealthSnapshotWriter: StorageHealthSnapshotWriter.Default);", MaintenanceRun)]
    [InlineData("StorageRetentionMaintenance.Run(a, b, c, goals, now, storageHealthSnapshotWriter: new StorageHealthSnapshotWriter());", MaintenanceRun)]
    [InlineData("StorageRetentionMaintenance.Run(a, b, fixture.ExecutionDirectory, goals, now, storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(other.ExecutionDirectory).Writer);", MaintenanceRun)]
    [InlineData("""
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, hostRoot, goals, now,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(hostRoot).Writer);
        """, MaintenanceRun)]
    [InlineData("""
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, other.ExecutionDirectory, goals, now,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(other.ExecutionDirectory).Writer);
        """, MaintenanceRun)]
    public void UnrootedSweeps_AreReported(string body, string family)
    {
        var sweep = Assert.Single(FindSweeps("class Sample { void Example() { " + body + " } }", "Sample.cs"));
        Assert.Equal(("Sample.cs", "Example", family, false), (sweep.File, sweep.Member, sweep.Family, sweep.Rooted));
        Assert.DoesNotContain(Exemptions, exemption => exemption.Matches(sweep, RepositoryTestsDirectory()));
    }

    [Theory]
    [InlineData("FixtureRootedStorageHealthWriter.RunRetentionSweep(fixture, null);")]
    [InlineData("""
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, fixture.ExecutionDirectory, goals, now,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory).Writer);
        """)]
    [InlineData("""
        var storage = new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory);
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, fixture.ExecutionDirectory, goals, now,
            storageHealthSnapshotWriter: storage.Writer);
        """)]
    [InlineData("""
        StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory, fixture.ExecutionDirectory, goals, now,
            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(
                fixture /* same fixture */ .ExecutionDirectory).Writer);
        """)]
    public void RootedSweeps_AreRecognized(string body)
    {
        var sweep = Assert.Single(FindSweeps("class Sample { void Example() { " + body + " } }", "Sample.cs"));
        Assert.True(sweep.Rooted);
    }

    [Fact]
    public void FixtureRun_RequiresARootedSweepInTheFixture()
    {
        const string source = """
            class Sample
            {
                void Example()
                {
                    var fixture = new Fixture();
                    fixture.Run();
                }

                class Fixture
                {
                    string ExecutionDirectory => root;

                    void Run() => StorageRetentionMaintenance.Run(LogDirectory, OrchestratorDirectory, ExecutionDirectory, goals, now,
                        storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(ExecutionDirectory).Writer);
                }
            }
            """;
        var rooted = FindSweeps(source, "Sample.cs");
        var unrooted = FindSweeps(source.Replace("new FixtureRootedStorageHealthWriter(ExecutionDirectory).Writer", "writer",
            StringComparison.Ordinal), "Sample.cs");
        Assert.True(Assert.Single(rooted, sweep => sweep.Family == FixtureRun).Rooted);
        Assert.False(Assert.Single(unrooted, sweep => sweep.Family == FixtureRun).Rooted);
    }

    [Theory]
    [InlineData("", "var ExecutionDirectory = hostRoot;", "")]
    [InlineData("string ExecutionDirectory", "", "hostRoot")]
    public void FixtureRun_RejectsShadowedExecutionDirectory(string parameters, string declaration, string arguments)
    {
        var source = $$"""
            class Sample
            {
                void Example(string hostRoot)
                {
                    var fixture = new Fixture();
                    fixture.Run({{arguments}});
                }

                class Fixture
                {
                    string hostRoot = "host";
                    string ExecutionDirectory => "fixture";
                    string LogDirectory => "fixture/logs";
                    string OrchestratorDirectory => "fixture/.orchestrator";

                    public void Run({{parameters}})
                    {
                        {{declaration}}
                        StorageRetentionMaintenance.Run(LogDirectory, OrchestratorDirectory, ExecutionDirectory, goals, now,
                            storageHealthSnapshotWriter: new FixtureRootedStorageHealthWriter(ExecutionDirectory).Writer);
                    }
                }
            }
            """;

        var sweeps = FindSweeps(source, "Sample.cs").ToArray();
        Assert.False(Assert.Single(sweeps, sweep => sweep.Family == MaintenanceRun).Rooted);
        Assert.False(Assert.Single(sweeps, sweep => sweep.Family == FixtureRun).Rooted);
    }

    [Theory]
    [InlineData("// fixture.Run();\n/* StorageRetentionMaintenance.Run(a, b, c, goals, now); */")]
    [InlineData("var text = \"StorageRetentionMaintenance.Run(a, b, c, goals, now);\";")]
    [InlineData("var text = \"\"\"fixture.Run();\"\"\";")]
    public void InertText_IsIgnored(string body) =>
        Assert.Empty(FindSweeps("class Sample { void Example() { " + body + " } }", "Sample.cs"));

    private static string RepositoryTestsDirectory() => Path.Combine(VerifiedRepositoryRoot.Find(), "tests");

    private static string InfrastructureSourcePath(string file) => "Mcg.AgentOrchestrator.Infrastructure.Tests/" + file;

    private static string RetentionSourcePath(string file) => InfrastructureSourcePath("StorageRetention/" + file);

    private static void WithSourceTree(Action<string> check)
    {
        var scanRoot = Path.Combine(Path.GetTempPath(), "mcg-retention-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scanRoot);
        try
        {
            check(scanRoot);
        }
        finally
        {
            Directory.Delete(scanRoot, recursive: true);
        }
    }

    private static string DescribeUnrootedSweep(Sweep sweep) =>
        $"{sweep.File}:{sweep.Line} {sweep.Member} {sweep.Family}: requires a fixture-rooted writer.";

    private static Sweep[] DiscoverSweeps(string scanRoot)
    {
        Assert.True(Directory.Exists(scanRoot), $"Missing test sources at '{scanRoot}'.");
        // A delegating wrapper can be declared in a file with no sweep names of its own.
        var trees = EnumerateSources(scanRoot).OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path),
                path: Path.GetRelativePath(scanRoot, path).Replace('\\', '/')))
            .ToArray();
        var fixtures = new RetentionSweepFixtureResolver(trees, ClassifyDirectSweep);
        return trees.SelectMany(tree => FindSweeps(tree, fixtures)).ToArray();
    }

    private static IEnumerable<string> EnumerateSources(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
            yield return file;

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(child);
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var file in EnumerateSources(child))
                yield return file;
        }
    }

    private static IEnumerable<Sweep> FindSweeps(string source, string file)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: file);
        AssertParses(tree);
        return FindSweeps(tree, new RetentionSweepFixtureResolver([tree], ClassifyDirectSweep));
    }

    private static IEnumerable<Sweep> FindSweeps(SyntaxTree tree, RetentionSweepFixtureResolver fixtures)
    {
        var parsed = false;
        foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var family = InvocationFamily(call);
            if (family is null)
                continue;

            var rooted = family == FixtureRun ? ClassifyFixtureSweep(call, fixtures) : ClassifyDirectSweep(call);
            if (rooted is null)
                continue;

            if (!parsed)
            {
                AssertParses(tree);
                parsed = true;
            }

            var member = call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
            yield return new(tree.FilePath, tree.GetLineSpan(call.Span).StartLinePosition.Line + 1,
                member ?? "<unknown member>", family, rooted.Value, call);
        }
    }

    private static void AssertParses(SyntaxTree tree) =>
        Assert.Empty(tree.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

    private static string? InvocationFamily(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Run" } access => NameOf(access.Expression) switch
        {
            "StorageRetentionMaintenance" => MaintenanceRun,
            "fixture" when access.Expression is IdentifierNameSyntax => FixtureRun,
            _ => null,
        },
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: "RunRetentionSweep" } access
            when NameOf(access.Expression) == "FixtureRootedStorageHealthWriter" => RootedSweep,
        _ => null,
    };

    private static bool? ClassifyDirectSweep(InvocationExpressionSyntax call) => InvocationFamily(call) switch
    {
        MaintenanceRun => HasRootedWriter(call),
        RootedSweep => true,
        _ => null,
    };

    private static bool? ClassifyFixtureSweep(InvocationExpressionSyntax call, RetentionSweepFixtureResolver fixtures)
    {
        var receiver = (IdentifierNameSyntax)((MemberAccessExpressionSyntax)call.Expression).Expression;
        var declaredType = DeclaredFixtureType(receiver);
        var namesSharedFixture = declaredType is IdentifierNameSyntax { Identifier.ValueText: nameof(RetentionReclaimFixture) }
            or AliasQualifiedNameSyntax { Alias.Identifier.ValueText: "global", Name.Identifier.ValueText: nameof(RetentionReclaimFixture) };
        return fixtures.Classify(call, receiver, namesSharedFixture);
    }

    private static bool HasRootedWriter(InvocationExpressionSyntax call)
    {
        var writer = call.ArgumentList.Arguments.FirstOrDefault(argument =>
            argument.NameColon?.Name.Identifier.ValueText == "storageHealthSnapshotWriter")?.Expression;
        if (writer is null)
            return false;

        var executionRoot = SweepDirectoryArgument(call, "executionDirectory", 2);
        var logDirectory = SweepDirectoryArgument(call, "logDirectory", 0);
        var orchestratorDirectory = SweepDirectoryArgument(call, "orchestratorDirectory", 1);
        // Matching writer and sweep roots is insufficient if both point outside the fixture.
        var usesFixtureDirectories = executionRoot switch
        {
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ExecutionDirectory" } access =>
                IsDirectoryOf(logDirectory, "LogDirectory", access.Expression) &&
                IsDirectoryOf(orchestratorDirectory, "OrchestratorDirectory", access.Expression),
            IdentifierNameSyntax { Identifier.ValueText: "ExecutionDirectory" } identifier =>
                MemberValue(ContainingType(call), "ExecutionDirectory") is not null &&
                logDirectory is IdentifierNameSyntax { Identifier.ValueText: "LogDirectory" } &&
                orchestratorDirectory is IdentifierNameSyntax { Identifier.ValueText: "OrchestratorDirectory" } &&
                BindsToInstanceMember(identifier),
            _ => false,
        };
        return usesFixtureDirectories && IsRootedWriter(writer, executionRoot, remaining: 6);
    }

    private static bool BindsToInstanceMember(IdentifierNameSyntax identifier)
    {
        var tree = identifier.SyntaxTree;
        // Only same-file member binding is needed here, so core library metadata is sufficient.
        var model = CSharpCompilation.Create("StorageRetentionSourceGuard", [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]).GetSemanticModel(tree);
        return model.GetSymbolInfo(identifier).Symbol is IPropertySymbol { IsStatic: false }
            or IFieldSymbol { IsStatic: false, IsReadOnly: true };
    }

    private static ExpressionSyntax? SweepDirectoryArgument(InvocationExpressionSyntax call, string name, int position) =>
        call.ArgumentList.Arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == name)
            ?.Expression ?? call.ArgumentList.Arguments.ElementAtOrDefault(position)?.Expression;

    private static bool IsDirectoryOf(ExpressionSyntax? directory, string property, ExpressionSyntax receiver) =>
        directory is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == property &&
        SyntaxFactory.AreEquivalent(access.Expression, receiver);

    private static bool IsRootedWriter(ExpressionSyntax? writer, ExpressionSyntax? expectedRoot, int remaining)
    {
        if (remaining == 0)
            return false;

        switch (writer)
        {
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Writer" } access:
                var construction = access.Expression is IdentifierNameSyntax local
                    ? LocalInitializer(local)
                    : access.Expression;
                return construction is ObjectCreationExpressionSyntax { ArgumentList: { } arguments } creation
                    && NameOf(creation.Type) == "FixtureRootedStorageHealthWriter"
                    && expectedRoot is not null
                    && SyntaxFactory.AreEquivalent(arguments.Arguments.FirstOrDefault()?.Expression, expectedRoot);
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Value", Expression: IdentifierNameSyntax field }:
                var lazyInitializer = MemberValue(ContainingType(field), field.Identifier.ValueText);
                return lazyInitializer is BaseObjectCreationExpressionSyntax { ArgumentList: { Arguments.Count: 1 } lazy }
                    && lazy.Arguments[0].Expression is LambdaExpressionSyntax { ExpressionBody: { } value }
                    && IsRootedWriter(value, expectedRoot, remaining - 1);
            case MemberAccessExpressionSyntax access:
                var owner = FixtureType(access.Expression);
                if (!UsesFixtureRoot(expectedRoot, access.Expression))
                    return false;

                return IsRootedWriter(MemberValue(owner, access.Name.Identifier.ValueText),
                    MemberValue(owner, "ExecutionDirectory"), remaining - 1);
            case IdentifierNameSyntax identifier:
                if (LocalInitializer(identifier) is { } initializer)
                    return IsRootedWriter(initializer, expectedRoot, remaining - 1);

                if (FindParameter(identifier) is not null)
                    return false;

                var containingType = ContainingType(identifier);
                return IsRootedWriter(MemberValue(containingType, identifier.Identifier.ValueText),
                    MemberValue(containingType, "ExecutionDirectory") ?? expectedRoot, remaining - 1);
            case ParenthesizedExpressionSyntax parenthesized:
                return IsRootedWriter(parenthesized.Expression, expectedRoot, remaining - 1);
            default:
                return false;
        }
    }

    private static bool UsesFixtureRoot(ExpressionSyntax? root, ExpressionSyntax fixture)
    {
        if (root is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ExecutionDirectory" } access)
            return false;

        if (SyntaxFactory.AreEquivalent(access.Expression, fixture))
            return true;

        // Some maintenance tests pass an OrchestratorWorkspace created for the same fixture.
        return access.Expression is IdentifierNameSyntax workspace &&
            LocalInitializer(workspace) is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax
                {
                    Expression: IdentifierNameSyntax { Identifier.ValueText: "OrchestratorWorkspace" },
                    Name.Identifier.ValueText: "ForDirectory",
                },
                ArgumentList.Arguments.Count: 1,
            } creation &&
            creation.ArgumentList.Arguments[0].Expression is MemberAccessExpressionSyntax
                { Name.Identifier.ValueText: "ExecutionDirectory" } workspaceRoot &&
            SyntaxFactory.AreEquivalent(workspaceRoot.Expression, fixture);
    }

    private static ExpressionSyntax? LocalInitializer(IdentifierNameSyntax identifier)
    {
        var member = identifier.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
        if (member is null)
            return null;

        var name = identifier.Identifier.ValueText;
        var declaration = member.DescendantNodes().OfType<VariableDeclaratorSyntax>().FirstOrDefault(variable =>
            variable.Identifier.ValueText == name && variable.SpanStart < identifier.SpanStart &&
            variable.Parent?.Parent?.Parent is BlockSyntax block && block.Span.Contains(identifier.Span));
        if (declaration is null || member.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment =>
                assignment.Left is IdentifierNameSyntax target && target.Identifier.ValueText == name))
            return null;

        return declaration.Initializer?.Value;
    }

    private static TypeDeclarationSyntax? FixtureType(ExpressionSyntax receiver)
    {
        if (receiver is not IdentifierNameSyntax identifier)
            return null;

        var declaredType = DeclaredFixtureType(identifier);
        if (declaredType is null || NameOf(declaredType) is not { } typeName)
            return null;

        return receiver.SyntaxTree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
            .FirstOrDefault(type => type.Identifier.ValueText == typeName);
    }

    private static TypeSyntax? DeclaredFixtureType(IdentifierNameSyntax identifier) =>
        (LocalInitializer(identifier) as ObjectCreationExpressionSyntax)?.Type ?? FindParameter(identifier)?.Type;

    private static ParameterSyntax? FindParameter(IdentifierNameSyntax identifier) =>
        identifier.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault()?.ParameterList.Parameters
            .FirstOrDefault(parameter => parameter.Identifier.ValueText == identifier.Identifier.ValueText);

    private static TypeDeclarationSyntax? ContainingType(SyntaxNode node) =>
        node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();

    private static ExpressionSyntax? MemberValue(TypeDeclarationSyntax? type, string name)
    {
        if (type is null)
            return null;

        var property = type.Members.OfType<PropertyDeclarationSyntax>()
            .FirstOrDefault(candidate => candidate.Identifier.ValueText == name);
        if (property is not null)
            return property.ExpressionBody?.Expression;

        var field = type.Members.OfType<FieldDeclarationSyntax>()
            .Where(candidate => candidate.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))
            .SelectMany(candidate => candidate.Declaration.Variables)
            .FirstOrDefault(variable => variable.Identifier.ValueText == name);
        if (field is null)
            return null;

        var values = type.Members.OfType<ConstructorDeclarationSyntax>()
            .SelectMany(constructor => constructor.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            .Where(assignment => assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                assignment.Left is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == name)
            .Select(assignment => assignment.Right);
        if (field.Initializer is { Value: { } initializer })
            values = values.Prepend(initializer);

        var definitions = values.Take(2).ToArray();
        return definitions.Length == 1 ? definitions[0] : null;
    }

    private static string? NameOf(SyntaxNode node) => node switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => null,
    };

    private sealed record Sweep(string File, int Line, string Member, string Family, bool Rooted, InvocationExpressionSyntax Call);

    private sealed record Exemption(string File, string Member, string Family, string Reason)
    {
        public bool Matches(Sweep sweep, string scanRoot) =>
            Path.GetFullPath(RetentionSourcePath(File), scanRoot) == Path.GetFullPath(sweep.File, scanRoot) &&
            sweep.Member == Member && sweep.Family == Family;
    }
}

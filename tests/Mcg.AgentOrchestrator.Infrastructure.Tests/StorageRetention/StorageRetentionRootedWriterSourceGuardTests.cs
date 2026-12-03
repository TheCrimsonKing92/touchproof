// Parallel-safe: reads StorageRetention test sources without changing them.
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

    private static readonly string[] ScenarioSources =
    [
        "LogDirectoryRetentionSweepScenarioTests.cs",
        "RetentionSweepCadenceScenarioTests.cs",
        "RetentionSweepResumeScenarioTests.cs",
        "SweepLeaseGateAdmissionScenarioTests.cs",
        "WorkerDispatchResidueSweepScenarioTests.cs",
        "MtpNoBuildReceiptIdentityTests.cs",
        "WorkerBuildScopeToolCacheRetentionTests.cs",
    ];

    [Fact]
    public void StorageRetentionSources_UseRootedWriters()
    {
        var sourceDirectory = StorageRetentionSourceDirectory();
        Assert.True(Directory.Exists(sourceDirectory), $"Missing StorageRetention sources at '{sourceDirectory}'.");
        var sources = Directory.EnumerateFiles(sourceDirectory, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(sourceDirectory, path).Replace('\\', '/'))
            .Where(path => !path.Split('/').Any(segment => segment is "bin" or "obj"))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        foreach (var requiredClass in MigratedClasses.Append(nameof(StorageRetentionRootedWriterSourceGuardTests)))
            Assert.Contains(requiredClass + ".cs", sources);

        var sharedFixturePath = Path.Combine(sourceDirectory, "..", nameof(RetentionReclaimFixture) + ".cs");
        var sharedFixture = CSharpSyntaxTree.ParseText(File.ReadAllText(sharedFixturePath), path: sharedFixturePath)
            .GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == nameof(RetentionReclaimFixture));
        var sweeps = sources.SelectMany(path =>
                FindSweeps(File.ReadAllText(Path.Combine(sourceDirectory, path)), path, sharedFixture))
            .ToArray();
        var unrooted = sweeps.Where(sweep => !sweep.Rooted).ToArray();
        var violations = unrooted.Where(sweep => !Exemptions.Any(exemption => exemption.Matches(sweep)))
            .Select(DescribeUnrootedSweep)
            .ToList();
        foreach (var exemption in Exemptions)
        {
            var matches = unrooted.Count(exemption.Matches);
            if (matches != 1)
                violations.Add($"{exemption.File} {exemption.Member} {exemption.Family}: expected one exempt sweep, found {matches}. {exemption.Reason}");
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        Assert.Contains(sweeps, sweep => sweep is
            { File: "FixtureRootedStorageHealthWriter.cs", Member: "RunRetentionSweep", Family: MaintenanceRun, Rooted: true });
        Assert.Contains(sweeps, sweep => sweep is
            { File: "StorageHealthSnapshotHeldEvidenceTests.cs", Family: FixtureRun, Rooted: true });
        var migrated = sweeps.Where(sweep => MigratedClasses.Contains(Path.GetFileNameWithoutExtension(sweep.File)))
            .ToArray();
        foreach (var migratedClass in MigratedClasses)
            Assert.Contains(migrated, sweep => sweep.File == migratedClass + ".cs" && sweep.Rooted);
        Assert.True(migrated.Length >= 19, $"Expected at least 19 migrated sweeps, found {migrated.Length}.");
    }

    [Fact]
    public void ScenarioSources_UseRootedWriters()
    {
        var violations = ScenarioSources.SelectMany(file => ScenarioViolations(file, ReadScenarioSource(file))).ToArray();
        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("LogDirectoryRetentionSweepScenarioTests.cs")]
    [InlineData("RetentionSweepCadenceScenarioTests.cs")]
    [InlineData("RetentionSweepResumeScenarioTests.cs")]
    [InlineData("SweepLeaseGateAdmissionScenarioTests.cs")]
    [InlineData("WorkerDispatchResidueSweepScenarioTests.cs")]
    [InlineData("MtpNoBuildReceiptIdentityTests.cs")]
    [InlineData("WorkerBuildScopeToolCacheRetentionTests.cs")]
    public void ScenarioSweepWithoutWriter_IsReported(string file)
    {
        Assert.Contains(file, ScenarioSources);
        var source = ReadScenarioSource(file);
        var root = CSharpSyntaxTree.ParseText(source, path: file).GetRoot();
        var call = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .First(invocation => InvocationFamily(invocation) == MaintenanceRun);
        var arguments = call.ArgumentList.Arguments;
        var writer = Assert.Single(arguments,
            argument => argument.NameColon?.Name.Identifier.ValueText == "storageHealthSnapshotWriter");
        var withoutWriter = root.ReplaceNode(call, call.WithArgumentList(call.ArgumentList.WithArguments(
            arguments.Remove(writer))));

        var violation = Assert.Single(ScenarioViolations(file, withoutWriter.ToFullString()));
        Assert.StartsWith(file + ":", violation, StringComparison.Ordinal);
        Assert.EndsWith(MaintenanceRun + ": requires a fixture-rooted writer.", violation, StringComparison.Ordinal);
        Assert.Empty(ScenarioViolations(file, source));
    }

    [Theory]
    [InlineData("var fixture = new RetentionReclaimFixture(); fixture.Run(null, goal);", FixtureRun)]
    [InlineData("fixture . Run();", FixtureRun)]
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
        Assert.DoesNotContain(Exemptions, exemption => exemption.Matches(sweep));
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

    private static string InfrastructureTestSourceDirectory() =>
        Path.Combine(VerifiedRepositoryRoot.Find(), "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");

    private static string StorageRetentionSourceDirectory() =>
        Path.Combine(InfrastructureTestSourceDirectory(), "StorageRetention");

    private static string ReadScenarioSource(string file)
    {
        var path = Path.Combine(InfrastructureTestSourceDirectory(), file);
        Assert.True(File.Exists(path), $"Missing retention sweep scenario source at '{path}'.");
        return File.ReadAllText(path);
    }

    private static IEnumerable<string> ScenarioViolations(string file, string source)
    {
        var sweeps = FindSweeps(source, file).ToArray();
        Assert.True(sweeps.Any(sweep => sweep.Family == MaintenanceRun), $"No retention sweep found in '{file}'.");
        return sweeps.Where(sweep => !sweep.Rooted).Select(DescribeUnrootedSweep);
    }

    private static string DescribeUnrootedSweep(Sweep sweep) =>
        $"{sweep.File}:{sweep.Line} {sweep.Member} {sweep.Family}: requires a fixture-rooted writer.";

    private static IEnumerable<Sweep> FindSweeps(string source, string file, TypeDeclarationSyntax? sharedFixture = null)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: file);
        Assert.Empty(tree.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var family = InvocationFamily(call);
            if (family is null)
                continue;

            var rooted = family switch
            {
                FixtureRun => HasRootedFixtureRun(call, sharedFixture),
                MaintenanceRun => HasRootedWriter(call),
                RootedSweep => true,
                _ => throw new InvalidOperationException(family),
            };
            var member = call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
            yield return new(file, tree.GetLineSpan(call.Span).StartLinePosition.Line + 1,
                member ?? "<unknown member>", family, rooted);
        }
    }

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

    private static bool HasRootedFixtureRun(InvocationExpressionSyntax call, TypeDeclarationSyntax? sharedFixture)
    {
        var type = FixtureType(((MemberAccessExpressionSyntax)call.Expression).Expression, sharedFixture);
        var sweeps = type?.Members.OfType<MethodDeclarationSyntax>().Where(method => method.Identifier.ValueText == "Run")
            .SelectMany(method => method.DescendantNodes().OfType<InvocationExpressionSyntax>())
            .Where(candidate => InvocationFamily(candidate) == MaintenanceRun)
            .ToArray();
        return sweeps is { Length: > 0 } && sweeps.All(HasRootedWriter);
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

    private static TypeDeclarationSyntax? FixtureType(ExpressionSyntax receiver, TypeDeclarationSyntax? sharedFixture = null)
    {
        if (receiver is not IdentifierNameSyntax identifier)
            return null;

        var declaredType = (LocalInitializer(identifier) as ObjectCreationExpressionSyntax)?.Type ??
            FindParameter(identifier)?.Type;
        if (declaredType is null || NameOf(declaredType) is not { } typeName)
            return null;

        var localType = receiver.SyntaxTree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
            .FirstOrDefault(type => type.Identifier.ValueText == typeName);
        return localType ?? (sharedFixture?.Identifier.ValueText == typeName ? sharedFixture : null);
    }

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

    private sealed record Sweep(string File, int Line, string Member, string Family, bool Rooted);

    private sealed record Exemption(string File, string Member, string Family, string Reason)
    {
        public bool Matches(Sweep sweep) => sweep.File == File && sweep.Member == Member && sweep.Family == Family;
    }
}

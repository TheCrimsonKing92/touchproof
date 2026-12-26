using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Reads candidate source and assembly metadata only, so it can run in parallel.
[LiveTreeStructural]
public sealed class EnvMutationLaneAuditGuardTestsForLaneA
{
    private const string AuditedConstraint = "EnvMutation";
    private const string TestPath = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";
    private const string DispatchSupport = TestPath + "WorkerDispatchTestSupport.cs";
    private const string InfrastructureSupport = TestPath + "InfrastructureTestSupport.cs";

    private static readonly string[] TerminalContractFilesRead =
    [
        DispatchSupport,
        InfrastructureSupport,
        TestPath + "InfrastructureTestSupportGitCommit.cs",
        TestPath + "InfrastructureTestSupportGitProbeSeam.cs",
        TestPath + "InfrastructureTestSupportStateSetup.cs",
        TestPath + "WorkerDispatchTestsSeededRepositoryFactory.cs",
        TestPath + "WorkerDispatchTestsSeededRepositoryFactory.TemplateCache.cs",
        TestPath + "TestOwnedDispatchProcesses.cs",
        TestPath + "AssemblyTempRedirect.cs",
        "tests/Mcg.AgentOrchestrator.TestSupport/SharedTestSupport.cs",
        "src/Mcg.AgentOrchestrator.Execution/Processes/BackgroundDispatchRunner.cs",
        "src/Mcg.AgentOrchestrator.Execution/Processes/ProtectedProcessIdentity.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalWorktrees.Create.cs",
        "src/Mcg.AgentOrchestrator.App/Program.cs",
        "src/Mcg.AgentOrchestrator.App/Cli/CliProtectedProcessEnvironment.cs",
        "src/Mcg.AgentOrchestrator.App/Cli/CliTimingRecorder.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorContinuitySupervisor.ProtectedIdentity.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorSupervisorHandoffSeam.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/OrchestratorDataRoot.cs",
        "src/Mcg.AgentOrchestrator.App/Orchestration/OrchestratorHome.cs",
    ];

    private static readonly AuditRow[] Audit =
    [
        // Follow-up candidate. These scopes change four variables and restore them on disposal.
        new(nameof(WorkerDispatchTestsWorkerResultClassification), [],
        [
            new("ClearWorkerSandboxEnv",
                new WriteIdentity(DispatchSupport, "WorkerDispatchTestSupport", "ClearWorkerSandboxEnv",
                    "Environment.SetEnvironmentVariable(WorkerSandboxOptions.EnabledVariable, null)", 1),
                new WriteIdentity(DispatchSupport, "WorkerDispatchTestSupport.WorkerSandboxEnvRestore", "Dispose",
                    "Environment.SetEnvironmentVariable(WorkerSandboxOptions.EnabledVariable, previous)", 1)),
            new("ClearProtectedPidEnvironment",
                new WriteIdentity(InfrastructureSupport, "InfrastructureTestSupport", "ClearProtectedPidEnvironment",
                    "Environment.SetEnvironmentVariable(CliProtectedProcessEnvironment.ProtectedPidVariable, null)", 1),
                new WriteIdentity(InfrastructureSupport, "InfrastructureTestSupport", "ClearProtectedPidEnvironment",
                    "Environment.SetEnvironmentVariable(CliProtectedProcessEnvironment.ProtectedStartTicksVariable, null)", 1),
                new WriteIdentity(InfrastructureSupport, "EnvironmentRestore", "Dispose",
                    "Environment.SetEnvironmentVariable(variableName, previousValue)", 1),
                new WriteIdentity(InfrastructureSupport, "EnvironmentRestore", "Dispose",
                    "Environment.SetEnvironmentVariable(secondVariableName, secondPreviousValue)", 1)),
            new("UseFixtureIsolatedDotnetRoot",
                new WriteIdentity(DispatchSupport, "WorkerDispatchTestSupport.FixtureIsolatedDotnetRootScope", "FixtureIsolatedDotnetRootScope",
                    "Environment.SetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable, _root)", 1),
                new WriteIdentity(DispatchSupport, "WorkerDispatchTestSupport.FixtureIsolatedDotnetRootScope", "Dispose",
                    "Environment.SetEnvironmentVariable(DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable, _previousValue)", 1)),
        ]),
        // none. The class file and its dispatch, repository, and lifecycle paths were read.
        new(nameof(WorkerDispatchTestsSubscriptionTerminalContract), TerminalContractFilesRead, []),
        // none. The submission case also reaches the in-process submission and ingestion paths.
        new(nameof(WorkerDispatchTestsSubscriptionTerminalContractSubmission),
        [
            .. TerminalContractFilesRead,
            TestPath + "WorkerResultSubmissionTests.cs",
            "src/Mcg.AgentOrchestrator.Execution/Workers/WorkerResultSubmission.cs",
            "src/Mcg.AgentOrchestrator.Execution/Workers/WorkerResultSubmissionIngestion.cs",
        ], []),
    ];

    private static readonly (string Lane, Type[] Candidates)[] UnauditedFollowUps =
    [
        ("Worker profiles",
        [
            typeof(AdvanceLoopTests),
            typeof(AdvanceLoopTestsBlockingWorkerRelease),
            typeof(AdvanceLoopTestsDispatchProcessLeakGuard),
            typeof(ConductLoopLockTests),
            typeof(ConductorLoopHandoffTests),
            typeof(GoalBacklogLinkTests),
            typeof(Mcg.AgentOrchestrator.Infrastructure.Tests.GoalLifecycleEventWriterTests),
            typeof(Mcg.AgentOrchestrator.Infrastructure.Tests.GoalLifecycleEventWriterTestsLandingAdmission),
            typeof(SqliteOrchestratorStateRepositoryTests),
            typeof(SqliteOrchestratorStateRepositoryTestsCrossProviderRelease),
            typeof(WorkerProfileTests),
            typeof(WorkspaceConsolidatorTests),
        ]),
        ("Worker dispatch fixtures B",
        [
            typeof(WorkerDispatchTestsSandboxLowIntegrity),
            typeof(WorkerDispatchTestsSubscriptionPreflight),
        ]),
        ("Worker dispatch fixtures C",
        [
            typeof(DispatchHostLifetimeHandoffTests),
            typeof(DispatchHostLifetimeHandoffTestsIdentityPolicy),
            typeof(DispatchHostLifetimeHandoffTestsWaitMessage),
            typeof(RealWorkerProcessGuardTests),
            typeof(WorkerDispatchTestsDispatchPreparation),
            typeof(WorkerDispatchTestsDispatchPreparationClaudeAuthProbeInjectionTests),
            typeof(WorkerDispatchTestsDispatchPreparationClaudeCredentials),
            typeof(WorkerDispatchTestsDispatchPreparationHostCommandProbe),
            typeof(WorkerDispatchTestsModelSelectionEnvMutation),
            typeof(WorkerProcessJobsTests),
            typeof(WorkerProcessJobsTestsBuildOutputLocator),
        ]),
    ];

    [Fact]
    public void Audit_agrees_with_lane_membership_collection_and_candidate_source()
    {
        var root = VerifiedRepositoryRoot.Find();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var census = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var constrained = census.Where(item => item.Constraint == AuditedConstraint)
            .Select(item => item.FullName).ToHashSet(StringComparer.Ordinal);
        var audited = Audit.Select(row => row.ClassName).ToHashSet(StringComparer.Ordinal);
        var runnable = GetType().Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && type.GetMethods().Any(method =>
                method.GetCustomAttributes(inherit: true).OfType<Xunit.v3.IFactAttribute>().Any()))
            .ToDictionary(type => type.FullName!, StringComparer.Ordinal);
        var selected = runnable.Where(entry => constrained.Contains(entry.Key) && audited.Contains(entry.Key.Split('.').Last())).ToDictionary(entry => entry.Key,
            entry => entry.Value.GetCustomAttributes(inherit: true).OfType<Xunit.v3.ICollectionAttribute>()
                .Any(attribute => attribute.Name == TestCollections.EnvMutation ||
                    attribute.Type == typeof(EnvMutationCollection)), StringComparer.Ordinal);

        CheckAuditSources(root, selected);
        foreach (var (_, candidates) in UnauditedFollowUps)
        {
            foreach (var candidate in candidates)
            {
                var name = candidate.FullName!;
                Assert.True(runnable.ContainsKey(name) && constrained.Contains(name) && !selected.ContainsKey(name),
                    $"{name} must be a runnable unaudited follow-up in {AuditedConstraint}.");
            }
        }
    }

    [Theory]
    [InlineData("consistent", null)]
    [InlineData("shifted lines", null)]
    [InlineData("covered repeat", null)]
    [InlineData("uncited nested type", null)]
    [InlineData("partial owner", null)]
    [InlineData("missing", "missing audit row")]
    [InlineData("duplicate", "duplicate audit rows")]
    [InlineData("outside lane", "outside the audited lane")]
    [InlineData("none in collection", "recorded none")]
    [InlineData("writer outside collection", "without EnvMutation membership")]
    [InlineData("moved owner", "write moved to owning type Other.Helper at Writes.cs:5-7")]
    [InlineData("removed write", "missing write occurrence 1 in Helper.Write. Current source: no matching write exists")]
    [InlineData("commented citation", "no matching write exists")]
    [InlineData("uncited in member", "uncited write in Helper.Write at Writes.cs:1-1")]
    [InlineData("uncited in owner", "uncited write in Helper.RunOther at Writes.cs:2-2")]
    [InlineData("excess repeat", "excess repeated write occurrence 2 in Helper.Write at Writes.cs:2-2")]
    [InlineData("ordinal gap", "uncited repeated write occurrence 2 in Helper.Write at Writes.cs:2-2")]
    [InlineData("changed variable", """changed write in Helper.Write at Writes.cs:2-2. Expected Environment.SetEnvironmentVariable("name", null), found Environment.SetEnvironmentVariable("changed", null)""")]
    [InlineData("duplicate identity", "duplicate write identity for occurrence 1 in Helper.Write. Current source: matching write at Writes.cs:1-1")]
    [InlineData("missing owner", "missing owning type Helper. Current source: no matching write exists")]
    [InlineData("missing member", "missing member Helper.Write. Current source: no matching write exists")]
    [InlineData("ambiguous member", "ambiguous member Helper.Write. Current source: matching write at Writes.cs:1-1")]
    [InlineData("disconnected helper", "no call to Write")]
    public void Audit_detects_disagreement(string scenario, string? expected)
    {
        const string call = """Environment.SetEnvironmentVariable("name", null)""";
        const string changedCall = """Environment.SetEnvironmentVariable("changed", null)""";
        const string movedCall = """
            Environment.SetEnvironmentVariable(
                "name", null
            )
            """;
        var identity = new WriteIdentity("Writes.cs", "Helper", "Write", scenario == "moved owner" ? movedCall : call, 1);
        var write = new Mutation("Write", scenario switch
        {
            "covered repeat" => [identity, identity with { Ordinal = 2 }],
            "ordinal gap" => [identity, identity with { Ordinal = 3 }],
            "duplicate identity" => [identity, identity],
            _ => [identity],
        });
        var row = new AuditRow("Example", [], scenario == "none in collection" ? [] : [write]);
        AuditRow[] rows = scenario switch
        {
            "missing" => [],
            "duplicate" => [row, row],
            "outside lane" => [row, row with { ClassName = "OtherExample" }],
            _ => [row],
        };
        var selected = new Dictionary<string, bool> { ["Example"] = scenario != "writer outside collection" };
        var classText = scenario == "disconnected helper" ? "class Example { }" : "class Example { void Run() => Write(); }";
        var helperText = scenario switch
        {
            "shifted lines" => $"// Unrelated change\n\nclass Helper {{ void Write() => {call}; }}",
            "moved owner" => $$"""
                class Helper { void Write() { } }
                namespace Other
                {
                    class Helper { void Write() =>
                        {{movedCall}}; }
                }
                """,
            "removed write" => "class Helper { void Write() { } }",
            "commented citation" => $"class Helper {{ /* {call} */ void Write() {{ }} }}",
            "uncited in member" => $"class Helper {{ void Write() {{ {call}; {changedCall}; }} }}",
            "uncited in owner" => $"class Helper {{ void Write() => {call};\nvoid RunOther() => {changedCall}; }}",
            "covered repeat" or "excess repeat" => $"class Helper {{ void Write() {{ {call};\n{call}; }} }}",
            "ordinal gap" => $"class Helper {{ void Write() {{ {call};\n{call};\n{call}; }} }}",
            "changed variable" => $"class Helper {{ void Write() {{\n{changedCall}; }} }}",
            "missing owner" => "class Other { }",
            "missing member" => "class Helper { }",
            "ambiguous member" => $"partial class Helper {{ void Write() => {call}; }}\npartial class Helper {{ void Write(int value) {{ }} }}",
            "uncited nested type" => $"class Helper {{ void Write() => {call}; class Nested {{ void Write() => {changedCall}; }} }}",
            "partial owner" => $"partial class Helper {{ }}\npartial class Helper {{ void Write() => {call}; }}",
            _ => $"class Helper {{ void Write() => {call}; }}",
        };
        var sources = new Dictionary<string, SyntaxNode?>
        {
            [row.SourcePath] = CSharpSyntaxTree.ParseText(classText).GetRoot(),
            ["Writes.cs"] = CSharpSyntaxTree.ParseText(helperText).GetRoot(),
        };

        var failures = FindDisagreements(rows, selected, sources).ToArray();
        if (expected is null)
            Assert.Empty(failures);
        else
            Assert.Contains(expected, Assert.Single(failures), StringComparison.Ordinal);
    }

    private static void CheckAuditSources(string root, IReadOnlyDictionary<string, bool> selected)
    {
        foreach (var path in Audit.SelectMany(row => row.FilesRead).Distinct(StringComparer.Ordinal))
            Assert.True(File.Exists(Path.Combine(root, path)), $"Audit source file is missing: {path}");

        var sources = Audit.Select(row => row.SourcePath)
            .Concat(Audit.SelectMany(row => row.Mutations).SelectMany(mutation => mutation.Writes).Select(write => write.Path))
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(path => path, path => ReadSource(root, path), StringComparer.Ordinal);
        var failures = FindDisagreements(Audit, selected, sources).ToArray();
        Assert.True(failures.Length == 0, string.Join(Environment.NewLine, failures));
    }

    private static SyntaxNode? ReadSource(string root, string path)
    {
        var fullPath = Path.Combine(root, path);
        return File.Exists(fullPath) ? CSharpSyntaxTree.ParseText(File.ReadAllText(fullPath)).GetRoot() : null;
    }

    private static IEnumerable<string> FindDisagreements(IReadOnlyList<AuditRow> rows,
        IReadOnlyDictionary<string, bool> selected, IReadOnlyDictionary<string, SyntaxNode?> sources)
    {
        var byClass = rows.ToLookup(row => row.ClassName, StringComparer.Ordinal);
        var identities = new List<WriteIdentity>();
        foreach (var className in byClass.Select(group => group.Key).Except(selected.Keys, StringComparer.Ordinal))
            yield return $"{className} is outside the audited lane.";
        foreach (var (className, inCollection) in selected)
        {
            var findings = byClass[className].ToArray();
            if (findings.Length != 1)
            {
                yield return findings.Length == 0 ? $"{className} is missing audit row."
                    : $"{className} has duplicate audit rows.";
                continue;
            }

            var row = findings[0];
            if (row.Mutations.Length == 0 && inCollection)
                yield return $"{className} recorded none but still has EnvMutation membership.";
            if (row.Mutations.Length > 0 && !inCollection)
                yield return $"{className} has cited writes without EnvMutation membership.";
            foreach (var failure in CheckFinding(row, rows, sources))
                yield return failure;
            identities.AddRange(row.Mutations.SelectMany(mutation => mutation.Writes));
        }

        foreach (var file in identities.GroupBy(identity => identity.Path, StringComparer.Ordinal))
            foreach (var failure in CheckFileWrites(file.Key, file, sources.GetValueOrDefault(file.Key)))
                yield return failure;
    }

    private static IEnumerable<string> CheckFinding(AuditRow row, IReadOnlyList<AuditRow> rows,
        IReadOnlyDictionary<string, SyntaxNode?> sources)
    {
        var classSource = sources.GetValueOrDefault(row.SourcePath)?.DescendantNodes()
            .OfType<ClassDeclarationSyntax>().SingleOrDefault(type => type.Identifier.ValueText == row.SimpleName);
        if (classSource is null)
        {
            yield return $"{row.SourcePath} does not contain {row.ClassName}.";
            yield break;
        }

        var calls = classSource.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => MemberName(call.Expression)).ToHashSet(StringComparer.Ordinal);
        if (row.Mutations.Length == 0)
        {
            var helpers = rows.SelectMany(other => other.Mutations).Select(mutation => mutation.Helper);
            var directWrites = classSource.DescendantNodes().Where(IsProcessWrite).ToArray();
            if (directWrites.Length > 0)
                yield return $"{row.ClassName} recorded none but calls a process-wide write at {Locations(row.SourcePath, directWrites)}.";
            else if (helpers.Any(calls.Contains))
                yield return $"{row.ClassName} recorded none but calls a process-wide write or a cited mutation helper.";
        }
        foreach (var mutation in row.Mutations)
        {
            if (!calls.Contains(mutation.Helper))
                yield return $"{row.SourcePath} has no call to {mutation.Helper}.";
        }
    }

    private static IEnumerable<string> CheckFileWrites(string path, IEnumerable<WriteIdentity> identities, SyntaxNode? source)
    {
        var nodes = source?.DescendantNodes().ToArray() ?? [];
        var owners = nodes.OfType<BaseTypeDeclarationSyntax>().ToLookup(QualifiedTypeName, StringComparer.Ordinal);
        var fileWrites = nodes.Where(IsProcessWrite).OrderBy(node => node.SpanStart).Select(DescribeWrite).ToArray();
        var writesByOwner = fileWrites.ToLookup(write => write.Owner, StringComparer.Ordinal);

        foreach (var owner in identities.GroupBy(identity => identity.Owner, StringComparer.Ordinal))
        {
            var members = owners[owner.Key].SelectMany(type => type.ChildNodes().OfType<MemberDeclarationSyntax>())
                .SelectMany(DeclaredMemberNames).ToLookup(name => name, StringComparer.Ordinal);
            var writesByMember = writesByOwner[owner.Key].ToLookup(write => write.Member, StringComparer.Ordinal);
            var citedMembers = owner.ToLookup(identity => identity.Member, StringComparer.Ordinal);

            foreach (var member in citedMembers)
            {
                var memberWrites = writesByMember[member.Key].ToArray();
                var reason = members[member.Key].Count() switch
                {
                    1 => null,
                    0 when !owners.Contains(owner.Key) => $"missing owning type {owner.Key}",
                    0 => $"missing member {owner.Key}.{member.Key}",
                    _ => $"ambiguous member {owner.Key}.{member.Key}",
                };
                if (reason is not null)
                {
                    foreach (var identity in member)
                        yield return $"{path}: {reason}. Current source: {CurrentMatch(identity, memberWrites, fileWrites)}. Expected {identity.Write}.";
                    continue;
                }

                foreach (var failure in CheckMemberWrites(member, memberWrites, fileWrites))
                    yield return failure;
            }

            foreach (var write in writesByOwner[owner.Key].Where(write => !citedMembers.Contains(write.Member)))
                yield return UncitedWrite(path, write);
        }
    }

    private static IEnumerable<string> CheckMemberWrites(IGrouping<string, WriteIdentity> identities,
        IReadOnlyList<SourceWrite> memberWrites, IReadOnlyList<SourceWrite> fileWrites)
    {
        var writesByText = memberWrites.ToLookup(write => write.Text, StringComparer.Ordinal);
        var cited = new HashSet<WriteIdentity>();
        var covered = new HashSet<SourceWrite>();
        var missing = new List<WriteIdentity>();
        foreach (var identity in identities)
        {
            var matches = writesByText[identity.Write].ToArray();
            var ordinal = identity.Ordinal;
            if (!cited.Add(identity))
            {
                yield return $"{identity.Path}: duplicate write identity for occurrence {ordinal} in {identity.Owner}.{identity.Member}. "
                    + $"Current source: {CurrentMatch(identity, matches, fileWrites)}. Expected {identity.Write}.";
            }
            else if (ordinal >= 1 && ordinal <= matches.Length)
                covered.Add(matches[ordinal - 1]);
            else
                missing.Add(identity);
        }

        var uncovered = memberWrites.Where(write => !covered.Contains(write)).ToArray();
        var citationsByText = cited.ToLookup(identity => identity.Write, StringComparer.Ordinal);
        // Report a replacement together with its missing citation when the pairing is unambiguous.
        if (missing.Count == 1 && uncovered.Length == 1 && !writesByText.Contains(missing[0].Write)
            && !citationsByText.Contains(uncovered[0].Text))
        {
            var identity = missing[0];
            var replacement = uncovered[0];
            yield return $"changed write in {identity.Owner}.{identity.Member} at {Location(identity.Path, replacement.Node)}. "
                + $"Expected {identity.Write}, found {replacement.Text}.";
            yield break;
        }

        foreach (var identity in missing)
            yield return $"{identity.Path}: missing write occurrence {identity.Ordinal} in {identity.Owner}.{identity.Member}. "
                + $"Current source: {CurrentMatch(identity, memberWrites, fileWrites)}. Expected {identity.Write}.";

        var path = identities.First().Path;
        foreach (var write in uncovered)
        {
            if (!citationsByText.Contains(write.Text))
            {
                yield return UncitedWrite(path, write);
                continue;
            }

            var ordinal = writesByText[write.Text].TakeWhile(match => match != write).Count() + 1;
            var reason = ordinal > citationsByText[write.Text].Max(identity => identity.Ordinal) ? "excess" : "uncited";
            yield return $"{reason} repeated write occurrence {ordinal} in {write.Owner}.{write.Member} at {Location(path, write.Node)}: {write.Text}.";
        }
    }

    private static string CurrentMatch(WriteIdentity identity, IEnumerable<SourceWrite> memberWrites,
        IReadOnlyList<SourceWrite> fileWrites)
    {
        var matches = memberWrites.Where(write => write.Text == identity.Write).Select(write => write.Node).ToArray();
        if (matches.Length > 0)
            return $"matching write at {Locations(identity.Path, matches)}";

        var otherOwner = fileWrites.FirstOrDefault(write => write.Owner is not null
            && write.Owner != identity.Owner && write.Text == identity.Write);
        return otherOwner is null ? "no matching write exists"
            : $"write moved to owning type {otherOwner.Owner} at {Location(identity.Path, otherOwner.Node)}";
    }

    private static string UncitedWrite(string path, SourceWrite write) =>
        $"uncited write in {write.Owner}.{write.Member} at {Location(path, write.Node)}: {write.Text}.";

    private static string Locations(string path, IEnumerable<SyntaxNode> nodes) =>
        string.Join(", ", nodes.Select(node => Location(path, node)));

    private static string Location(string path, SyntaxNode node)
    {
        var span = node.GetLocation().GetLineSpan();
        return $"{path}:{span.StartLinePosition.Line + 1}-{span.EndLinePosition.Line + 1}";
    }

    private static SourceWrite DescribeWrite(SyntaxNode node)
    {
        var owner = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
        var member = node.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault(candidate => candidate.Parent == owner);
        var name = member switch
        {
            BaseFieldDeclarationSyntax field => field.Declaration.Variables
                .FirstOrDefault(variable => variable.Span.Contains(node.Span))?.Identifier.ValueText,
            not null => DeclaredMemberNames(member).FirstOrDefault(),
            _ => null,
        };
        return new SourceWrite(node, owner is null ? null : QualifiedTypeName(owner),
            name ?? $"<{member?.Kind().ToString() ?? "type declaration"}>", node.ToString());
    }

    private static string QualifiedTypeName(BaseTypeDeclarationSyntax type) =>
        string.Join(".", type.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax ns => string.Concat(ns.Name.DescendantTokens().Select(token => token.ValueText)),
            TypeDeclarationSyntax { TypeParameterList: { } parameters } generic => $"{generic.Identifier.ValueText}`{parameters.Parameters.Count}",
            BaseTypeDeclarationSyntax declaration => declaration.Identifier.ValueText,
            _ => null,
        }).OfType<string>());

    private static IEnumerable<string> DeclaredMemberNames(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax declaration => [declaration.Identifier.ValueText],
        ConstructorDeclarationSyntax declaration => [declaration.Identifier.ValueText],
        DestructorDeclarationSyntax declaration => [$"~{declaration.Identifier.ValueText}"],
        PropertyDeclarationSyntax declaration => [declaration.Identifier.ValueText],
        EventDeclarationSyntax declaration => [declaration.Identifier.ValueText],
        BaseFieldDeclarationSyntax declaration => declaration.Declaration.Variables.Select(variable => variable.Identifier.ValueText),
        EnumMemberDeclarationSyntax declaration => [declaration.Identifier.ValueText],
        _ => [],
    };

    private static bool IsProcessWrite(SyntaxNode node) => node switch
    {
        InvocationExpressionSyntax call => MemberName(call.Expression) is "SetEnvironmentVariable" or "SetCurrentDirectory",
        AssignmentExpressionSyntax assignment => MemberName(assignment.Left) == "CurrentDirectory",
        _ => false,
    };

    private static string? MemberName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        _ => null,
    };

    private sealed record AuditRow(string ClassName, string[] FilesRead, Mutation[] Mutations)
    {
        public string SimpleName => ClassName.Split('.', '+')[^1];
        public string SourcePath => TestPath + SimpleName + ".cs";
    }

    private sealed record Mutation(string Helper, params WriteIdentity[] Writes);
    private sealed record WriteIdentity(string Path, string Owner, string Member, string Write, int Ordinal);
    private sealed record SourceWrite(SyntaxNode Node, string? Owner, string Member, string Text);
}

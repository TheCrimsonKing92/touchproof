using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static AcceptanceSelectedExecutionProjectFixture;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

// Parallel-safe: each live selection owns its fixture repository and cache identity.
public sealed class AcceptanceSelectedExecutionChangedTestClassTests
{
    private const string OwnerCheck = "owner console tests";
    private const string MalformedClassBaseline = "namespace Candidate; public class MalformedTests { [Xunit.Fact] public void Runs() { } }";
    private static readonly string OwnerDirectory = Path.GetDirectoryName(OwnerConsoleTestsProject)!;
    private static readonly string ChangedFile = Path.Combine(OwnerDirectory, "ChangedTests.cs");
    private static readonly string MalformedFile = Path.Combine(OwnerDirectory, "MalformedTests.cs");
    private static readonly string NotesFile = Path.Combine(OwnerDirectory, "notes.txt");

    public static TheoryData<string> UnboundedSyntaxErrors => new()
    {
        "namespace Candidate; public class MalformedTests { int value = ; [Xunit.Fact] public void Runs() { } }",
        "namespace Candidate; public class MalformedTests { [Xunit.Fact] public void Runs() { }",
        "namespace Candidate; public class MalformedTests : { [Xunit.Fact] public void Runs() { } }",
        // Keep the class identity stable between the primed selection input and the live project scan.
        MalformedClassBaseline + " namespace { }",
        "namespace Candidate; public class MalformedTests { public int Broken => ; }",
        "namespace Candidate; public class MalformedTests { [Xunit.Fact] public void Runs() { try { int value = 1; finally { } } }",
        "namespace Candidate; public class MalformedTests { int value = ; [Xunit.Fact] public void Runs() { int other = ; } }",
        "namespace Candidate; public class MalformedTests { [Xunit.Fact] public void Runs() {\n#error Broken directive\n} }"
    };

    [Fact]
    public void LiveSession_ChangedClassSource_NarrowsCheckToDeclarationsAndReach()
    {
        using var repository = Repository();
        WriteTests(repository);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, [ChangedFile]);
        var lane = Transform(session);

        Assert.Equal("narrowed", lane.Disposition);
        Assert.Equal(new[] { "Candidate.ChangedFirstTests", "Candidate.ChangedSecondTests", "Candidate.ReachedTests" },
            lane.SelectedClasses);
        Assert.Equal(new[] { "Candidate.UnrelatedTests" }, lane.SkippedClasses);
        Assert.Equal("(FullyQualifiedName=Candidate.ChangedFirstTests|FullyQualifiedName=Candidate.ChangedSecondTests|FullyQualifiedName=Candidate.ReachedTests)",
            lane.Filter);
        var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
        Assert.Equal(lane.Filter, check.Arguments[^1]);
    }

    [Fact]
    public void Classify_UnselectedNonCSharpFile_AddsNoWholeProjectOrSeed()
    {
        using var repository = Repository();
        repository.Write(NotesFile, "Developer notes");
        AddOwnerProjectItems(repository, """
            <None Include="other.txt" CopyToOutputDirectory="PreserveNewest" />
            <EmbeddedResource Include="Resources\**\*.txt" />
            """);

        var seeds = ClassifyChanges(repository.Root, new(repository.Root), NotesFile);

        Assert.Empty(seeds.WholeProjects);
        Assert.Empty(seeds.MappedSources);
        Assert.Empty(seeds.DeclaredClassesByProject);
        Assert.Empty(seeds.HelperOnlyProjects);
    }

    [Fact]
    public void LiveSession_UnselectedNonCSharpFile_NarrowsWithMappedChange()
    {
        using var repository = Repository();
        WriteTests(repository);
        repository.Write(NotesFile, "Developer notes");
        AddOwnerProjectItems(repository, """<Content Include="other.txt" />""");
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root,
            [ChangedFile, NotesFile]);

        var lane = Transform(session);

        Assert.Equal("narrowed", lane.Disposition);
        Assert.Equal(new[] { "Candidate.ChangedFirstTests", "Candidate.ChangedSecondTests", "Candidate.ReachedTests" },
            lane.SelectedClasses);
        Assert.Equal(new[] { "Candidate.UnrelatedTests" }, lane.SkippedClasses);
        Assert.Equal("(FullyQualifiedName=Candidate.ChangedFirstTests|FullyQualifiedName=Candidate.ChangedSecondTests|FullyQualifiedName=Candidate.ReachedTests)",
            lane.Filter);
        var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
        Assert.Equal(lane.Filter, check.Arguments[^1]);
    }

    [Theory]
    [InlineData("""<EmbeddedResource Include="notes.txt" />""")]
    [InlineData("""<Content Include="other.txt; .\Notes.TXT" />""")]
    [InlineData("""<None Include="notes.txt" CopyToOutputDirectory="PreserveNewest" />""")]
    [InlineData("""<None Include="notes.txt" />""")]
    [InlineData("""<None Update="notes.txt" />""")]
    [InlineData("""<None Remove="notes.txt" />""")]
    [InlineData("""<AdditionalFiles Include="notes.txt" />""")]
    [InlineData("""<TestData Include="notes.txt" />""")]
    [InlineData("""<Content Include="**\n?tes.txt" />""")]
    [InlineData("""<None Include="$(DataDir)notes.txt" />""")]
    public void Classify_PotentialProjectItemMatch_RetainsWholeProject(string item)
    {
        using var repository = Repository();
        repository.Write(NotesFile, "Test input");
        var routing = new ImpactReplayChangedSourceRouting(repository.Root);
        Assert.Empty(ClassifyChanges(repository.Root, routing, NotesFile).WholeProjects);

        // Keep routing fixed so only the current worktree project declaration can change the decision.
        AddOwnerProjectItems(repository, item);
        var seeds = ClassifyChanges(repository.Root, routing, NotesFile);

        Assert.Equal(OwnerConsoleTestsProject, Assert.Single(seeds.WholeProjects));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("Directory.Build.props")]
    [InlineData("shared.targets")]
    [InlineData("Strings.resx")]
    [InlineData("Strings.resources")]
    public void Classify_DefiningProjectOrResourceFile_RetainsWholeProject(string file)
    {
        using var repository = Repository();
        var change = file == "project" ? OwnerConsoleTestsProject : Path.Combine(OwnerDirectory, file);
        if (file != "project")
            repository.Write(change, "changed");

        var seeds = ClassifyChanges(repository.Root, new(repository.Root), change);

        Assert.Equal(OwnerConsoleTestsProject, Assert.Single(seeds.WholeProjects));
    }

    [Theory]
    [InlineData("void Runs() { int value = /*value*/; }")]
    [InlineData("ConsoleReached() { int value = /*value*/; }")]
    [InlineData("static ConsoleReached() { int value = /*value*/; }")]
    [InlineData("int Value { get { return 1 + /*value*/; } }")]
    [InlineData("int Value { set { int other = /*value*/; } }")]
    [InlineData("int Value { init { int other = /*value*/; } }")]
    [InlineData("int this[int index] { get { return index + /*value*/; } }")]
    [InlineData("void Runs() { void Local() { int value = /*value*/; } }")]
    public void Classify_BoundedBodySyntaxError_SeedsLikeCleanSource(string member)
    {
        using var repository = Repository();
        var source = $$"""
            namespace Candidate;
            public class ConsoleReached { {{member}} }
            public class ConsoleGuard { }
            """;
        repository.Write(ChangedFile, source.Replace("/*value*/", "1", StringComparison.Ordinal));
        var clean = ClassifyChanges(repository.Root, new(repository.Root), ChangedFile);
        var brokenSource = source.Replace("/*value*/", "", StringComparison.Ordinal);
        Assert.Contains(CSharpSyntaxTree.ParseText(brokenSource).GetDiagnostics(),
            diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        repository.Write(ChangedFile, brokenSource);
        var broken = ClassifyChanges(repository.Root, new(repository.Root), ChangedFile);

        Assert.Empty(clean.WholeProjects);
        Assert.Equal(ChangedFile, Assert.Single(clean.MappedSources));
        var cleanDeclarations = Assert.Single(clean.DeclaredClassesByProject);
        Assert.Equal(OwnerConsoleTestsProject, cleanDeclarations.Key);
        Assert.Equal(new[] { "Candidate.ConsoleGuard", "Candidate.ConsoleReached" }, cleanDeclarations.Value.Order(StringComparer.Ordinal));

        Assert.Empty(broken.WholeProjects);
        Assert.Equal(clean.MappedSources.Order(StringComparer.Ordinal), broken.MappedSources.Order(StringComparer.Ordinal));
        var brokenDeclarations = Assert.Single(broken.DeclaredClassesByProject);
        Assert.Equal(cleanDeclarations.Key, brokenDeclarations.Key);
        Assert.Equal(cleanDeclarations.Value.Order(StringComparer.Ordinal), brokenDeclarations.Value.Order(StringComparer.Ordinal));
        Assert.Equal(clean.HelperOnlyProjects.Order(StringComparer.Ordinal), broken.HelperOnlyProjects.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(UnboundedSyntaxErrors))]
    public void Classify_UnboundedSyntaxError_RetainsWholeProject(string source)
    {
        using var repository = Repository();
        repository.Write(MalformedFile, source);

        var seeds = ClassifyChanges(repository.Root, new(repository.Root), MalformedFile);

        Assert.Equal(OwnerConsoleTestsProject, Assert.Single(seeds.WholeProjects));
        Assert.Empty(seeds.MappedSources);
        Assert.Empty(seeds.DeclaredClassesByProject);
        Assert.Empty(seeds.HelperOnlyProjects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Classify_UnreadableProjectOrChangedFile_RetainsWholeProject(bool malformedProject)
    {
        using var repository = Repository();
        repository.Write(NotesFile, "Developer notes");
        var routing = new ImpactReplayChangedSourceRouting(repository.Root);
        Assert.Empty(ClassifyChanges(repository.Root, routing, NotesFile).WholeProjects);

        if (malformedProject)
            repository.Write(OwnerConsoleTestsProject, "<Project>");
        else
            File.Delete(Path.Combine(repository.Root, NotesFile));

        var seeds = ClassifyChanges(repository.Root, routing, NotesFile);

        Assert.Equal(OwnerConsoleTestsProject, Assert.Single(seeds.WholeProjects));
    }

    [Fact]
    public void Classify_FileUnderReferencedNestedProject_RetainsWholeProject()
    {
        using var repository = Repository();
        var notes = Path.Combine(OwnerDirectory, "Probe", "notes.txt");
        repository.Write(notes, "Nested project input");
        repository.Write(Path.Combine(OwnerDirectory, "Probe", "Probe.csproj"), """
            <Project><ItemGroup><Content Include="notes.txt" /></ItemGroup></Project>
            """);
        var routing = new ImpactReplayChangedSourceRouting(repository.Root);
        Assert.Empty(ClassifyChanges(repository.Root, routing, notes).WholeProjects);

        AddOwnerProjectItems(repository, """<ProjectReference Include="Probe\Probe.csproj" />""");
        var seeds = ClassifyChanges(repository.Root, routing, notes);

        Assert.Equal(OwnerConsoleTestsProject, Assert.Single(seeds.WholeProjects));
    }

    [Fact]
    public void LiveSession_MixedTestAndHelperSource_NarrowsToDeclaredClassAndHelperReach()
    {
        using var repository = Repository();
        var mixedFile = WriteMixedTests(repository);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, [mixedFile]);
        var lane = Transform(session);

        Assert.Equal("narrowed", lane.Disposition);
        Assert.Equal(new[] { "Candidate.HelperConsumerTests", "Candidate.MixedTests" }, lane.SelectedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SkippedClasses);
        Assert.Equal("(FullyQualifiedName=Candidate.HelperConsumerTests|FullyQualifiedName=Candidate.MixedTests)", lane.Filter);
        var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
        Assert.Equal(lane.Filter, check.Arguments[^1]);
    }

    [Fact]
    public void LiveSession_ClassAndRecordSource_NarrowsToDeclaredClassAndRecordReach()
    {
        using var repository = Repository();
        var mixedFile = WriteClassAndRecordTests(repository);
        var helperFile = Path.Combine(OwnerDirectory, "UnusedRecord.cs");
        repository.Write(helperFile, "namespace Candidate; public record UnusedRecord(int Value);");

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root,
            [mixedFile, helperFile]);
        var lane = Transform(session);

        Assert.Equal("narrowed", lane.Disposition);
        Assert.Equal(new[] { "Candidate.MixedRecordTests", "Candidate.RecordHelperConsumerTests" }, lane.SelectedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SkippedClasses);
        Assert.Equal("(FullyQualifiedName=Candidate.MixedRecordTests|FullyQualifiedName=Candidate.RecordHelperConsumerTests)", lane.Filter);
        var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
        Assert.Equal(lane.Filter, check.Arguments[^1]);
    }

    [Fact]
    public void LiveSession_HelperOnlySource_NarrowsToHelperReach()
    {
        using var repository = Repository();
        string[] changes = [WriteHelperOnlyTests(repository)];
        var reach = ReverseDependencyTestImpactReader.Read(repository.Root, changes, bypassCache: true,
            propagateShippingSourceReach: true, additionalTargetTestProjects: [CliTestsProject, OwnerConsoleTestsProject]);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, reach.Outcome);
        Assert.Contains("HelperOnlyConsumerTests", reach.TestClassNames);
        Assert.DoesNotContain("UnrelatedTests", reach.TestClassNames);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        var lane = Transform(session);

        Assert.Equal("narrowed", lane.Disposition);
        Assert.Equal(new[] { "Candidate.HelperOnlyConsumerTests" }, lane.SelectedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SkippedClasses);
        Assert.Contains("Candidate.ChangedFirstTests", lane.SkippedClasses);
        Assert.Equal("(FullyQualifiedName=Candidate.HelperOnlyConsumerTests)", lane.Filter);
        var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
        Assert.Equal(lane.Filter, check.Arguments[^1]);
    }

    [Fact]
    public void LiveSession_RecordAndStructOnlySource_NarrowsToConsumerReach()
    {
        using var repository = Repository();
        string[] changes = [WriteRecordOnlyTests(repository, """
            namespace Candidate;
            public record OnlyRecord(int Value);
            public struct OnlyStruct { }
            """)];
        var reach = ReverseDependencyTestImpactReader.Read(repository.Root, changes, bypassCache: true,
            propagateShippingSourceReach: true, additionalTargetTestProjects: [CliTestsProject, OwnerConsoleTestsProject]);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, reach.Outcome);
        Assert.Contains("RecordConsumerTests", reach.TestClassNames);
        Assert.DoesNotContain("UnrelatedTests", reach.TestClassNames);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        var lane = Transform(session);

        Assert.Equal("narrowed", lane.Disposition);
        Assert.Equal(new[] { "Candidate.RecordConsumerTests" }, lane.SelectedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SkippedClasses);
        Assert.Contains("Candidate.ChangedFirstTests", lane.SkippedClasses);
        Assert.Equal("(FullyQualifiedName=Candidate.RecordConsumerTests)", lane.Filter);
        var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
        Assert.Equal(lane.Filter, check.Arguments[^1]);
    }

    [Fact]
    public void LiveSession_TestReach_RetainsReaderReachedClassAndSkipsUnreachedClass()
    {
        using var repository = Repository();
        WriteTests(repository);
        string[] changes = [ChangedFile];
        var reach = ReverseDependencyTestImpactReader.Read(repository.Root, changes, bypassCache: true,
            propagateShippingSourceReach: true, additionalTargetTestProjects: [CliTestsProject, OwnerConsoleTestsProject]);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, reach.Outcome);
        Assert.Contains("ReachedTests", reach.TestClassNames);
        Assert.DoesNotContain("UnrelatedTests", reach.TestClassNames);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        var graphSourceRead = false;
        var graphSourcePath = Path.GetFullPath(RepositoryTestReachTests.RepositoryFixture.Source, repository.Root);
        // The lane and support inventories read test sources. The reach reader also reads the project graph's shipping sources.
        var lane = SelectionFileReadProbe.Observe((_, path, _) =>
            graphSourceRead |= path.Equals(graphSourcePath, StringComparison.OrdinalIgnoreCase),
            () => Transform(session));

        Assert.True(graphSourceRead, "The live selection did not read the project graph for test reach.");
        Assert.Equal("narrowed", lane.Disposition);
        Assert.Contains("Candidate.ReachedTests", lane.SelectedClasses);
        Assert.Equal(new[] { "Candidate.UnrelatedTests" }, lane.SkippedClasses);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("linked")]
    public void LiveSession_MappedAndUnmappableChanges_RetainsWholeProject(string kind)
    {
        using var repository = Repository();
        WriteTests(repository);
        var extraChange = OwnerConsoleTestsProject;
        if (kind == "linked")
        {
            extraChange = "shared/LinkedTests.cs";
            repository.Write(extraChange, "namespace Candidate; public class LinkedTests { [Xunit.Fact] public void Runs() { } }");
            var include = Path.GetRelativePath(Path.Combine(repository.Root, OwnerDirectory), Path.Combine(repository.Root, extraChange));
            var projectText = File.ReadAllText(Path.Combine(repository.Root, OwnerConsoleTestsProject));
            repository.Write(OwnerConsoleTestsProject, projectText.Replace("</Project>",
                $"<ItemGroup><Compile Include=\"{include}\" /></ItemGroup></Project>", StringComparison.Ordinal));
        }

        var mappedOnly = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, [ChangedFile]);
        Assert.Equal("narrowed", Transform(mappedOnly).Disposition);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root,
            [ChangedFile, extraChange]);
        var lane = Transform(session);

        Assert.Equal("retained", lane.Disposition);
        Assert.Null(lane.Filter);
        Assert.Empty(lane.SkippedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
        var original = Assert.Single(Checks, item => item.Name == OwnerCheck);
        Assert.Same(original, Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck));
    }

    [Fact]
    public void LiveSession_MethodBodySyntaxError_NarrowsToDeclaredClassAndReach()
    {
        using var repository = Repository();
        WriteTests(repository);
        repository.Write(MalformedFile, MalformedClassBaseline);
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root,
            [ChangedFile, MalformedFile]);
        // Load the inventory while the source is valid so the session reaches seed classification with the malformed source.
        Assert.Empty(session.ReadSupportFallbacks());
        repository.Write(MalformedFile, MalformedClassBaseline.Replace("Runs() { }", "Runs() { int value = ; }", StringComparison.Ordinal));

        var lane = Transform(session);

        Assert.Equal("narrowed", lane.Disposition);
        Assert.Equal(new[] { "Candidate.ChangedFirstTests", "Candidate.ChangedSecondTests", "Candidate.MalformedTests", "Candidate.ReachedTests" },
            lane.SelectedClasses);
        Assert.Equal(new[] { "Candidate.UnrelatedTests" }, lane.SkippedClasses);
        Assert.Equal("(FullyQualifiedName=Candidate.ChangedFirstTests|FullyQualifiedName=Candidate.ChangedSecondTests|FullyQualifiedName=Candidate.MalformedTests|FullyQualifiedName=Candidate.ReachedTests)",
            lane.Filter);
        var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
        Assert.Equal(lane.Filter, check.Arguments[^1]);
    }

    [Theory]
    [MemberData(nameof(UnboundedSyntaxErrors))]
    public void LiveSession_UnboundedSyntaxError_RetainsWholeProject(string source)
    {
        using var repository = Repository();
        WriteTests(repository);
        repository.Write(MalformedFile, MalformedClassBaseline);
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root,
            [ChangedFile, MalformedFile]);
        Assert.Empty(session.ReadSupportFallbacks());
        repository.Write(MalformedFile, source);

        var lane = Transform(session);

        Assert.Equal("retained", lane.Disposition);
        Assert.Null(lane.Filter);
        Assert.Empty(lane.SkippedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
        var original = Assert.Single(Checks, item => item.Name == OwnerCheck);
        Assert.Same(original, Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck));
    }

    [Theory]
    [InlineData("public int Broken => ;", "retained", null)]
    [InlineData("public int Broken { get { return Value + ; } }", "narrowed", "(FullyQualifiedName=Candidate.RecordConsumerTests)")]
    public void LiveSession_RecordSourceWithSyntaxError_UsesErrorShape(string member, string disposition, string? filter)
    {
        using var repository = Repository();
        var recordFile = WriteRecordOnlyTests(repository);
        string[] changes = [recordFile];
        var valid = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        Assert.Equal("narrowed", Transform(valid).Disposition);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        // Prime the inventory while the source is valid so seed classification sees the syntax error.
        Assert.Empty(session.ReadSupportFallbacks());
        var source = $$"""namespace Candidate; public record OnlyRecord(int Value) { {{member}} }""";
        Assert.Contains(CSharpSyntaxTree.ParseText(source).GetDiagnostics(),
            diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        repository.Write(recordFile, source);
        var lane = Transform(session);

        Assert.Equal(disposition, lane.Disposition);
        Assert.Equal(filter, lane.Filter);
        if (filter is null)
        {
            Assert.Empty(lane.SkippedClasses);
            Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
        }
        else
        {
            Assert.Equal("Candidate.RecordConsumerTests", Assert.Single(lane.SelectedClasses));
            Assert.Contains("Candidate.UnrelatedTests", lane.SkippedClasses);
            var check = Assert.Single(session.TransformProjectChecks(Checks), item => item.Name == OwnerCheck);
            Assert.Equal(filter, check.Arguments[^1]);
        }
    }

    [Fact]
    public void LiveSession_SourceWithoutType_RetainsWholeChangedProject()
    {
        using var repository = Repository();
        var recordFile = WriteRecordOnlyTests(repository);
        var noTypeFile = Path.Combine(OwnerDirectory, "NoType.cs");
        repository.Write(noTypeFile, "namespace Candidate; public record UnusedRecord(int Value);");
        var mapped = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, [recordFile]);
        Assert.Equal("narrowed", Transform(mapped).Disposition);

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root,
            [recordFile, noTypeFile]);
        // Prime the support scan with a declaration so seed classification sees the no-type source.
        Assert.Empty(session.ReadSupportFallbacks());
        repository.Write(noTypeFile, "namespace Candidate; // No type declarations");
        var lane = Transform(session);

        Assert.Equal("retained", lane.Disposition);
        Assert.Null(lane.Filter);
        Assert.Empty(lane.SkippedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
    }

    [Fact]
    public void LiveSession_TestReachUnavailable_RetainsWholeChangedProject()
    {
        using var repository = Repository();
        WriteTests(repository);
        File.Delete(Path.Combine(repository.Root, CliTestsProject));

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, [ChangedFile]);
        var lane = Transform(session);

        Assert.Equal("retained", lane.Disposition);
        Assert.Null(lane.Filter);
        Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
    }

    [Fact]
    public void LiveSession_HelperOnlySourceTestReachUnavailable_RetainsWholeChangedProject()
    {
        using var repository = Repository();
        string[] changes = [WriteHelperOnlyTests(repository)];
        var mapped = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        Assert.Equal("narrowed", Transform(mapped).Disposition);

        File.Delete(Path.Combine(repository.Root, CliTestsProject));

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        var lane = Transform(session);

        Assert.Equal("retained", lane.Disposition);
        Assert.Null(lane.Filter);
        Assert.Empty(lane.SkippedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
    }

    [Fact]
    public void LiveSession_RecordSourceTestReachUnavailable_RetainsWholeChangedProject()
    {
        using var repository = Repository();
        string[] changes = [WriteRecordOnlyTests(repository)];
        var mapped = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        Assert.Equal("narrowed", Transform(mapped).Disposition);

        File.Delete(Path.Combine(repository.Root, CliTestsProject));
        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        var lane = Transform(session);

        Assert.Equal("retained", lane.Disposition);
        Assert.Null(lane.Filter);
        Assert.Empty(lane.SkippedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
    }

    [Fact]
    public void LiveSession_MixedSourceTestReachUnavailable_RetainsWholeChangedProject()
    {
        using var repository = Repository();
        string[] changes = [WriteMixedTests(repository)];
        var mapped = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        Assert.Equal("narrowed", Transform(mapped).Disposition);

        File.Delete(Path.Combine(repository.Root, CliTestsProject));

        var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce, repository.Root, changes);
        var lane = Transform(session);

        Assert.Equal("retained", lane.Disposition);
        Assert.Null(lane.Filter);
        Assert.Empty(lane.SkippedClasses);
        Assert.Contains("Candidate.UnrelatedTests", lane.SelectedClasses);
    }

    private static AcceptanceChangedTestClassSeeds ClassifyChanges(string root, ImpactReplayChangedSourceRouting routing,
        string change) => AcceptanceChangedTestClassSeeds.Classify(root, routing, [Path.GetFullPath(change, root)], Scheduled,
        check => Inventories.Single(item => item.Project == check.Project));

    private static void AddOwnerProjectItems(RepositoryTestReachTests.RepositoryFixture repository, string items)
    {
        var project = File.ReadAllText(Path.Combine(repository.Root, OwnerConsoleTestsProject));
        repository.Write(OwnerConsoleTestsProject, project.Replace("</Project>",
            $"<PropertyGroup><EnableDefaultNoneItems>false</EnableDefaultNoneItems></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>",
            StringComparison.Ordinal));
    }

    private static AcceptanceSelectedExecutionLane Transform(AcceptanceSelectedExecutionSession session)
    {
        session.Transform(AcceptanceSelectedExecutionFixture.Lanes, Scheduled);
        Assert.True(session.Applied);
        return Assert.Single(session.ProjectChecks, item => item.Project == OwnerConsoleTestsProject).Lane;
    }

    private static void WriteTests(RepositoryTestReachTests.RepositoryFixture repository)
    {
        repository.Write("tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ATests.cs",
            "namespace Candidate; public class A { [Xunit.Fact] public void Runs() { } }");
        repository.Write(ChangedFile, """
            namespace Candidate;
            public class ChangedFirstTests { [Xunit.Fact] public void Runs() { } }
            public class ChangedSecondTests { [Xunit.Fact] public void Runs() { } }
            """);
        repository.Write(Path.Combine(OwnerDirectory, "ReachedTests.cs"),
            "namespace Candidate; public class ReachedTests { private ChangedFirstTests value; [Xunit.Fact] public void Runs() { } }");
        repository.Write(Path.Combine(OwnerDirectory, "UnrelatedTests.cs"),
            "namespace Candidate; public class UnrelatedTests { [Xunit.Fact] public void Runs() { } }");
    }

    private static string WriteHelperOnlyTests(RepositoryTestReachTests.RepositoryFixture repository)
    {
        WriteTests(repository);
        var helperFile = Path.Combine(OwnerDirectory, "OnlyHelper.cs");
        repository.Write(helperFile, "namespace Candidate; internal class OnlyHelper { }");
        repository.Write(Path.Combine(OwnerDirectory, "HelperOnlyConsumerTests.cs"), """
            namespace Candidate;
            public class HelperOnlyConsumerTests { private OnlyHelper value; [Xunit.Fact] public void Runs() { } }
            """);
        return helperFile;
    }

    private static string WriteRecordOnlyTests(RepositoryTestReachTests.RepositoryFixture repository,
        string source = "namespace Candidate; public record OnlyRecord(int Value);")
    {
        WriteTests(repository);
        var recordFile = Path.Combine(OwnerDirectory, "OnlyRecord.cs");
        repository.Write(recordFile, source);
        repository.Write(Path.Combine(OwnerDirectory, "RecordConsumerTests.cs"), """
            namespace Candidate;
            public class RecordConsumerTests { private OnlyRecord value; [Xunit.Fact] public void Runs() { } }
            """);
        return recordFile;
    }

    private static string WriteClassAndRecordTests(RepositoryTestReachTests.RepositoryFixture repository)
    {
        WriteTests(repository);
        var mixedFile = Path.Combine(OwnerDirectory, "MixedRecordTests.cs");
        repository.Write(mixedFile, """
            namespace Candidate;
            public class MixedRecordTests { [Xunit.Fact] public void Runs() { } }
            public record MixedRecord(int Value);
            """);
        repository.Write(Path.Combine(OwnerDirectory, "RecordHelperConsumerTests.cs"), """
            namespace Candidate;
            public class RecordHelperConsumerTests { private MixedRecord value; [Xunit.Fact] public void Runs() { } }
            """);
        return mixedFile;
    }

    private static string WriteMixedTests(RepositoryTestReachTests.RepositoryFixture repository)
    {
        WriteTests(repository);
        var mixedFile = Path.Combine(OwnerDirectory, "MixedTests.cs");
        repository.Write(mixedFile, """
            namespace Candidate;
            public class MixedTests { [Xunit.Fact] public void Runs() { } }
            internal class MixedHelper { }
            """);
        repository.Write(Path.Combine(OwnerDirectory, "HelperConsumerTests.cs"), """
            namespace Candidate;
            public class HelperConsumerTests { private MixedHelper value; [Xunit.Fact] public void Runs() { } }
            """);
        return mixedFile;
    }
}

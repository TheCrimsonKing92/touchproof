using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.FocusedEvidenceRequestResolver;

public sealed class FocusedEvidenceSourceIndexTests : IDisposable
{
    private const string Folder = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/";
    private const string Parent = Folder + "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const string First = Folder + "First/Mcg.AgentOrchestrator.Infrastructure.First.Tests.csproj";
    private const string Second = Folder + "Second/Mcg.AgentOrchestrator.Infrastructure.Second.Tests.csproj";
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly Dictionary<string, int> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _facts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _texts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _parses = new(StringComparer.OrdinalIgnoreCase);
    private readonly AcceptanceGateEngineSettings _settings = new()
    {
        MaxConcurrentShards = 2,
        MtpInvocations = [new() { Project = Parent }, new() { Project = First }, new() { Project = Second }]
    };

    public FocusedEvidenceSourceIndexTests()
    {
        foreach (var project in new[] { Parent, First, Second })
        {
            var directory = Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, project))!);
            File.WriteAllText(Path.Combine(_root, project), "<Project />");
            foreach (var name in Names(project))
                File.WriteAllText(Path.Combine(directory.FullName, name + ".cs"),
                    $"namespace Suite; public class {name} {{ [Xunit.Fact] public void Runs() {{ }} }}");
            File.WriteAllText(Path.Combine(directory.FullName, "Extra.cs"),
                "namespace Suite; public class Outer { public record Inner; }");
        }
    }

    private static IEnumerable<string> Names(string project) =>
        Enumerable.Range(0, 14).Select(i => $"{(project == Parent ? "Main" : project == First ? "One" : "Two")}{i:D2}Tests");

    private static string Filter(IEnumerable<string> names) =>
        string.Join('|', names.Select(name => "FullyQualifiedName~" + name));

    private FocusedEvidenceSourceIndex CreateIndex(string root, Action<string>? onBudgetLookup = null) => new(root,
        (tree, project) =>
        {
            _projects[project] = _projects.GetValueOrDefault(project) + 1;
            return EnumerateFocusedEvidenceSourceFiles(tree, project);
        },
        (path, tree) =>
        {
            _facts[path] = _facts.GetValueOrDefault(path) + 1;
            return FocusedEvidenceDeclarationFactStore.Current.Read(path, tree);
        },
        path =>
        {
            _texts[path] = _texts.GetValueOrDefault(path) + 1;
            return File.ReadAllText(path);
        },
        path => _parses[path] = _parses.GetValueOrDefault(path) + 1,
        onBudgetLookup);

    [Fact]
    public void ClassFilesPreserveOrderedSimpleQualifiedAndNestedMatches()
    {
        var index = CreateIndex(_root);
        foreach (var term in new[] { "Inner", " Outer.Inner ", "Suite.Outer.Inner", "inner", "Other.Inner" })
        {
            var expected = EnumerateFocusedEvidenceSourceFiles(_root, Parent)
                .Where(path => FocusedEvidenceDeclarationFactStore.Current.Read(path, _root).Types.Any(type =>
                    FocusedEvidenceParsedRootCache.FocusedEvidenceTypeMatches(type.Name, term))).ToArray();
            Assert.Equal(expected, FindFocusedEvidenceClassFiles(_root, Parent, term, index));
        }
        Assert.Equal(3, index.FindClassFiles(Parent, "Inner").Count);
        Assert.Equal(45, _facts.Count);
        Assert.All(_facts.Values, count => Assert.Equal(1, count));
        Assert.Equal(1, Assert.Single(_projects).Value);
    }

    [Fact]
    public void ExpansionAndBudgetShareItemsAndFactsAcrossProjects()
    {
        string[] projects = [Parent, First, Second];
        var request = Filter(projects.SelectMany(project => Names(project).Take(10)));
        var index = CreateIndex(_root);
        Assert.True(TryBuildFocusedEvidenceChecks(request, _settings, _root, out var checks,
            out _, out var rejection, sourceIndex: index), rejection.Detail);
        Assert.True(TryBuildFocusedEvidenceChecks(request, _settings, _root, out var baseline,
            out _, out var failure), failure.Detail);
        Assert.Equal(baseline.Select(check => (check.Project, string.Join(" ", check.Arguments))),
            checks.Select(check => (check.Project, string.Join(" ", check.Arguments))));
        Assert.Equal(projects.Order(), checks.Select(check => check.Project!).Order());
        foreach (var project in projects)
        {
            var terms = Names(project).Take(10).ToArray();
            var arm = Assert.Single(checks, check => check.Project == project);
            Assert.Equal(terms, arm.FocusedEvidenceTokens.Select(token => token.Value).Order());
            var expected = terms.Select(name => KeyValuePair.Create("Suite." + name, name)).ToArray();
            var actual = ReadFocusedEvidenceBudgetDeclarations(_root, project, terms, index);
            Assert.Equal(expected, actual.OrderBy(pair => pair.Key));
            Assert.Equal(ReadFocusedEvidenceBudgetDeclarations(_root, project, terms).OrderBy(pair => pair.Key),
                actual.OrderBy(pair => pair.Key));
            Assert.Equal(1, _projects[project]);
        }
        Assert.Equal(45, _facts.Count);
        Assert.Equal(45, _texts.Count);
        Assert.Equal(30, _parses.Count);
        Assert.Empty(ReadFocusedEvidenceBudgetDeclarations(_root, Parent, ["Absent"], index));
        Assert.Equal("Inner", ReadFocusedEvidenceBudgetDeclarations(_root, First, ["inner"], index)["Suite.Outer.Inner"]);
        Assert.Equal(31, _parses.Count);
        Assert.All(_facts.Values.Concat(_texts.Values).Concat(_parses.Values), count => Assert.Equal(1, count));
    }

    [Fact]
    public void PackParallelSharesOneIndexAcrossBothResolutions()
    {
        var factories = 0;
        var lookups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var plan = FocusedEvidenceOverflowPacker.PackParallel(Filter(Names(Parent)), _settings, _root,
            new History(), out var reason, root =>
            {
                factories++;
                return CreateIndex(root, path => lookups[path] = lookups.GetValueOrDefault(path) + 1);
            });
        Assert.True(plan is { LaneCount: 2 }, reason);
        Assert.Equal(1, factories);
        // Each resolution scans the parent budget once, including cached files on the packed pass.
        Assert.Equal(45, lookups.Count);
        Assert.All(lookups.Values, count => Assert.Equal(2, count));
        Assert.Equal(3, _projects.Count);
        Assert.All(_projects.Values, count => Assert.Equal(1, count));
        Assert.Equal(45, _texts.Count);
        Assert.All(_texts.Values, count => Assert.Equal(1, count));
    }

    private sealed class History : IClassDurationHistory
    {
        public double? PredictSeconds(string projectQualifiedClass) => 10;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

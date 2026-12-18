using System.Collections;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Provenance = Mcg.AgentOrchestrator.App.Orchestration.PreTesterChangedFileGuardClasses.Provenance;

public sealed class PreTesterClassNameBatchLookupTests
{
    public static TheoryData<string[], string[], string?> LookupCases => new()
    {
        { ["A.B.FooTests"], ["A.B.FooTests"], null },
        { ["FooTests"], ["A.B.FooTests"], null },
        { ["FooTests"], ["A.FooTests", "B.FooTests"], "FooTests" },
        { ["A.FooTests"], ["A.FooTests", "X.A.FooTests"], "A.FooTests" },
        { ["FooTests"], ["A.FooTests", "A.FooTests", "B.FooTests"], "FooTests" },
        { ["ooTests"], ["A.FooTests"], "ooTests" },
        { ["A"], ["A.FooTests"], "A" },
        { ["B.FooTests"], ["A.B.FooTests", "C.FooTests"], null },
        { ["Absent"], ["A.FooTests"], "Absent" },
        { ["FooTests", "FooTests"], ["A.FooTests"], null },
        { ["FooTests", "FooTests"], ["A.FooTests", "B.FooTests"], "FooTests" },
        { [], ["A.FooTests"], null },
        { ["A", "B"], [], "A" },
        { ["FooTests", "footests"], ["A.FooTests"], "footests" },
        { ["Container+NestedTests"], ["Fixture.Container+NestedTests"], null },
        { ["NestedTests"], ["Fixture.Container+NestedTests"], "NestedTests" },
        { ["Ok", "Missing1", "Ambig", "Missing2"], ["A.Ok", "A.Ambig", "B.Ambig"], "Missing1" },
        { ["Ambig", "Missing1", "Ok", "Missing2"], ["A.Ok", "A.Ambig", "B.Ambig"], "Ambig" },
        { [""], ["A."], null },
        { [".FooTests"], ["A..FooTests"], null },
    };

    [Theory]
    [MemberData(nameof(LookupCases))]
    public void FirstUnresolvedClassMatchesReference(string[] names, string[] fullNames, string? expected)
    {
        var inventory = CreateInventory(fullNames);
        var counted = new CountingInventory(inventory);
        var reference = ReferenceFirstUnresolvedClass(names, inventory);

        Assert.Equal(expected, reference);
        Assert.Equal(reference, PreTesterReverseDependencySelections.FirstUnresolvedClass(names, counted));
        Assert.Equal(1, counted.EnumerationCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void FirstUnresolvedClassEnumeratesInventoryOnce(int requestedCount)
    {
        string[] allNames = ["A", "B", "C", "D"];
        var names = allNames[..requestedCount];
        var inventory = CreateInventory(["Fixture.A", "Fixture.B", "Fixture.C", "Fixture.D"]);
        var counted = new CountingInventory(inventory);
        var reference = new CountingInventory(inventory);

        Assert.Null(ReferenceFirstUnresolvedClass(names, reference));
        Assert.Equal(requestedCount, reference.EnumerationCount);
        Assert.Null(PreTesterReverseDependencySelections.FirstUnresolvedClass(names, counted));
        Assert.Equal(1, counted.EnumerationCount);
    }

    [Theory]
    [InlineData("A.FooTests", null)]
    [InlineData("FooTests", "FooTests")]
    [InlineData("Missing", "Missing")]
    public void CompleteSelectionMatchesReference(string name, string? expectedUnresolved)
    {
        string[] names = ["FirstTests", name, "FirstTests"];
        string[] paths = ["src/X.cs"];
        var inventory = CreateInventory(["A.FirstTests", "A.FooTests", "B.FooTests"]);
        var counted = new CountingInventory(inventory);
        var referenceProgress = new List<string>();
        var actualProgress = new List<string>();
        var cost = new ReverseDependencyEvidenceCostRule.Decision(true, "stub");
        var classesByProject = new Dictionary<string, IReadOnlyList<string>>
        {
            [DeclaredTestProjectCatalog.InfrastructurePath] = names
        };

        var referenceUnresolved = ReferenceFirstUnresolvedClass(names, inventory);
        var reference = PreTesterReverseDependencySelections.CompleteSelection(
            names, referenceUnresolved, paths, referenceProgress.Add, _ => cost, out var referenceCost, classesByProject);
        var unresolved = PreTesterReverseDependencySelections.FirstUnresolvedClass(names, counted);
        var actual = PreTesterReverseDependencySelections.CompleteSelection(
            names, unresolved, paths, actualProgress.Add, _ => cost, out var actualCost, classesByProject);

        Assert.Equal(expectedUnresolved, referenceUnresolved);
        Assert.Equal(reference.Selections.ToArray(), actual.Selections.ToArray());
        Assert.Equal(reference.Provenance.ToArray(), actual.Provenance.ToArray());
        Assert.Equal(referenceProgress, actualProgress);
        Assert.Equal(referenceCost, actualCost);
        if (expectedUnresolved is null)
        {
            Assert.Equal(new[] { "FirstTests", name }, actual.Selections.Select(selection => selection.TestClass));
            Assert.Empty(actualProgress);
        }
        else
        {
            Assert.Empty(actual.Selections);
            Assert.Equal(
                $"PRE_TESTER_GUARD_SELECTED class={expectedUnresolved} kind=reverse-dependency-unresolved reason=class-match-not-unique path=src/X.cs",
                Assert.Single(actualProgress));
        }
        Assert.Equal(1, counted.EnumerationCount);
    }

    public static TheoryData<string[], string[], string?> CoupledLookupCases
    {
        get
        {
            var cases = LookupCases;
            cases.Add(["First", "Ambig", "Missing", "Last", "First"],
                ["A.Last", "A.Ambig", "B.Ambig", "B.First"], "Ambig");
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(CoupledLookupCases))]
    public void CoupledResolutionMatchesReference(string[] names, string[] fullNames, string? expectedUnresolved)
    {
        const string label = "Fixture";
        string[] triggers = ["src/X.cs", "src/Y.cs"];
        var inventory = CreateInventory(fullNames);
        var reference = ReferenceCoupledResolution(label, names, inventory, triggers);
        var selected = new List<FindingEvidenceSelection>();
        var provenance = new List<Provenance>();
        var progress = new List<string>();

        PreTesterCoupledClassSelections.ResolveCheck(label, names, () => inventory, triggers,
            progress.Add, selected, provenance);

        Assert.Equal(reference.Selections.ToArray(), selected.ToArray());
        Assert.Equal(reference.Provenance.ToArray(), provenance.ToArray());
        Assert.Equal(reference.Progress.ToArray(), progress.ToArray());
        if (expectedUnresolved is null)
            Assert.Equal(names, selected.Select(selection => selection.TestClass));
        else
            Assert.Equal($"PRE_TESTER_GUARD_SELECTED class={expectedUnresolved} kind=coupled-impact-unresolved path=src/X.cs",
                progress.First());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(4, 1)]
    public void CoupledResolutionEnumeratesInventoryOnce(int requestedCount, int expectedEnumerations)
    {
        string[] allNames = ["A", "B", "C", "D"];
        var names = allNames[..requestedCount];
        var inventory = CreateInventory(["Fixture.A", "Fixture.B", "Fixture.C", "Fixture.D"]);
        var counted = new CountingInventory(inventory);
        var referenceInventory = new CountingInventory(inventory);
        string[] triggers = ["src/X.cs"];
        var reference = ReferenceCoupledResolution("Fixture", names, referenceInventory, triggers);
        var selected = new List<FindingEvidenceSelection>();
        var progress = new List<string>();

        PreTesterCoupledClassSelections.ResolveCheck("Fixture", names, () => counted, triggers,
            progress.Add, selected, []);

        Assert.Equal(requestedCount, referenceInventory.EnumerationCount);
        Assert.Equal(expectedEnumerations, counted.EnumerationCount);
        Assert.Equal(reference.Selections.ToArray(), selected.ToArray());
        Assert.Empty(progress);
    }

    [Fact]
    public void CoupledScanFailureLeavesEveryNameUnresolved()
    {
        string[] names = ["First", "Second"];
        string[] triggers = ["src/X.cs", "src/Y.cs"];
        Exception[] scanFailures = [new IOException(), new InvalidDataException(), new UnauthorizedAccessException()];
        foreach (var failure in scanFailures)
        {
            var selected = new List<FindingEvidenceSelection>();
            var provenance = new List<Provenance>();
            var progress = new List<string>();

            PreTesterCoupledClassSelections.ResolveCheck("Fixture", names, () => throw failure, triggers,
                progress.Add, selected, provenance);

            Assert.Empty(selected);
            Assert.Empty(provenance);
            Assert.Equal(new[]
            {
                "PRE_TESTER_GUARD_SELECTED class=First kind=coupled-impact-unresolved path=src/X.cs",
                "PRE_TESTER_GUARD_SELECTED class=Second kind=coupled-impact-unresolved path=src/X.cs",
            }, progress);
        }

        var unexpected = new InvalidOperationException();
        Assert.Same(unexpected, Assert.Throws<InvalidOperationException>(() =>
            PreTesterCoupledClassSelections.ResolveCheck("Fixture", names, () => throw unexpected, triggers,
                _ => { }, [], [])));
    }

    private static (List<FindingEvidenceSelection> Selections, List<Provenance> Provenance, List<string> Progress)
        ReferenceCoupledResolution(string label, IReadOnlyList<string> names,
            IEnumerable<AcceptanceTestClassDescriptor> inventory, IReadOnlyList<string> triggers)
    {
        var selected = new List<FindingEvidenceSelection>();
        var provenance = new List<Provenance>();
        var progress = new List<string>();
        foreach (var name in names)
        {
            if (inventory.Count(item => item.FullName == name ||
                    item.FullName.EndsWith("." + name, StringComparison.Ordinal)) != 1)
            {
                progress.Add($"PRE_TESTER_GUARD_SELECTED class={name} kind=coupled-impact-unresolved path={triggers[0]}");
                continue;
            }

            selected.Add(new(label, name));
            provenance.AddRange(triggers.Select(path => new Provenance(name, "coupled-impact", path)));
        }
        return (selected, provenance, progress);
    }

    private static AcceptanceTestClassDescriptor[] CreateInventory(string[] fullNames) =>
        fullNames.Select(fullName => new AcceptanceTestClassDescriptor(fullName, null)).ToArray();

    private static string? ReferenceFirstUnresolvedClass(
        IReadOnlyList<string> names, IEnumerable<AcceptanceTestClassDescriptor> inventory)
    {
        foreach (var name in names)
            if (inventory.Count(item => item.FullName == name ||
                    item.FullName.EndsWith("." + name, StringComparison.Ordinal)) != 1)
                return name;
        return null;
    }

    private sealed class CountingInventory(IEnumerable<AcceptanceTestClassDescriptor> inventory)
        : IEnumerable<AcceptanceTestClassDescriptor>
    {
        public int EnumerationCount { get; private set; }

        public IEnumerator<AcceptanceTestClassDescriptor> GetEnumerator()
        {
            EnumerationCount++;
            return inventory.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

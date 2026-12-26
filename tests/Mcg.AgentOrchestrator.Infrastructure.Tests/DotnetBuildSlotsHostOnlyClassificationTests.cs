using System.Reflection;
using System.Reflection.Emit;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[LiveTreeStructural]
public sealed class DotnetBuildSlotsHostOnlyClassificationTests
{
    private static readonly Assembly RootAssembly = typeof(DotnetBuildSlotsHostOnlyClassificationTests).Assembly;
    internal static readonly Lazy<Assembly> ConductorAssembly = new(() =>
    {
        var name = Path.GetFileNameWithoutExtension(DeclaredTestProjectCatalog.ConductorPath);
        var configuration = RootAssembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var location = TestBuildOutputLocator.Locate(name, configuration, requiredFileName: name + ".dll");
        Assert.True(location.Directory is not null, string.Join(Environment.NewLine, location.TriedPaths));
        return Assembly.LoadFrom(Path.Combine(location.Directory, name + ".dll"));
    });

    internal const string HostOnly = "DotnetBuildSlotsHostOnly";
    internal const string Ordinary = "ordinary";
    internal const string BreakawayRequired = "breakaway-required";
    internal const string HostToolRequired = "host-tool-required";

    private const string NoRunner = "executes in no runner";
    private const string OwnedParentExecution =
        "runner=acceptance gate lane DotnetBuildSlotsHostOnly 1; parent-job=OwnedProcessGroup.Attach";

    private static readonly Dictionary<ushort, OpCode> Opcodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(opcode => unchecked((ushort)opcode.Value));

    [Fact]
    public void ClassificationMatchesDiscoveredTestsAndCollections() =>
        ValidateClassification(ReadClassification(InfrastructureTestSupport.FindRepositoryRoot()), DiscoverTests().ToArray());

    [Fact]
    public void ClassificationMatchesBreakawaySkipAndCurrentExecution()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var rows = ReadClassification(root);
        var check = Assert.Single(AcceptanceGateEngineSettings.Load(root).DeclaredDotnetTestChecks,
            item => item.Project == DeclaredTestProjectCatalog.ConductorPath);
        var tests = DiscoverTests().ToLookup(test => (test.Class.FullName!, test.Method.Name));
        foreach (var row in rows.Where(row => row.Verdict != HostToolRequired))
        {
            var (testClass, method, fact) = Assert.Single(tests[(row.CurrentClass, row.Test)]);
            var requiresBreakaway = DependsOnBreakaway(testClass, method, fact);
            if (row.Verdict == Ordinary)
            {
                Assert.False(requiresBreakaway, $"{row.CurrentClass}.{row.Test} requires breakaway to run.");
                continue;
            }

            var execution = testClass.Assembly == ConductorAssembly.Value
                ? $"runner=acceptance gate check {check.Name}; parent-job=OwnedProcessGroup.Attach"
                : OwnedParentExecution;
            Assert.Equal(requiresBreakaway ? NoRunner : execution, row.CurrentExecution);
            if (!requiresBreakaway)
            {
                Assert.True(fact.Skip is null ||
                    (fact.SkipType is null && fact.SkipWhen is null && fact.SkipUnless == "IsWindows"),
                    $"{row.Test} records gate execution but has a skip other than its Windows platform check.");
                Assert.Contains(ReferencedMethods(method),
                    target => target.DeclaringType == typeof(OwnedProcessGroup) &&
                        target.Name == nameof(OwnedProcessGroup.Attach));
            }
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("stale")]
    [InlineData("ordinary-in-host-only")]
    [InlineData("retained-outside-host-only")]
    public void InvalidClassificationFails(string defect)
    {
        var hostClass = typeof(DotnetBuildEnvironmentManagerTestsLocalHostOnlyHandleProbe);
        var regularClass = typeof(DotnetBuildSlotsHostOnlyClassificationTests);
        var hostTest = (Class: hostClass,
            Method: hostClass.GetMethod(nameof(DotnetBuildEnvironmentManagerTestsLocalHostOnlyHandleProbe.LockAttributionHandleProbeReturnsResultsForRealHeldFile))!,
            Fact: new FactAttribute());
        var regularTest = (Class: regularClass, Method: regularClass.GetMethod(nameof(InvalidClassificationFails))!,
            Fact: new FactAttribute());
        var valid = new ClassificationRow(hostTest.Method.Name, hostTest.Class.FullName!, HostToolRequired, "fixture");
        ClassificationRow[] rows = defect switch
        {
            "missing" => [],
            "duplicate" => [valid, valid],
            "stale" => [valid, valid with { Test = "DeletedTest" }],
            "ordinary-in-host-only" => [valid with { Verdict = Ordinary }],
            _ => [valid, new(regularTest.Method.Name, regularTest.Class.FullName!, BreakawayRequired, "fixture")]
        };

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ValidateClassification(rows, [hostTest, regularTest]));
    }

    [Fact]
    public void BreakawayDependencyIsFoundInConditionsAndTestBodies()
    {
        const BindingFlags privateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        var testClass = typeof(DotnetBuildSlotsHostOnlyClassificationTests);
        var body = testClass.GetMethod(nameof(CheckBreakawayViaHelper), privateStatic)!;
        var ordinary = testClass.GetMethod(nameof(OrdinaryBody), privateStatic)!;
        var condition = new FactAttribute
        {
            Skip = "Requires breakaway.",
            SkipType = typeof(ConductorLoopHandoffTestConditions),
            SkipUnless = nameof(ConductorLoopHandoffTestConditions.IsWindowsBreakawayPermitted)
        };

        Assert.True(DependsOnBreakaway(testClass, ordinary, condition));
        Assert.True(DependsOnBreakaway(testClass, body, new FactAttribute()));
        Assert.False(DependsOnBreakaway(testClass, ordinary, new FactAttribute()));
    }

    internal static IReadOnlyList<ClassificationRow> ReadClassification(string repository)
    {
        const string header = "| Test | Original class | Current class | Asserts | Verdict | Current execution |";
        var lines = File.ReadAllLines(Path.Combine(repository, "docs", "dotnet-build-slots-host-only-classification.md"));
        var table = Array.IndexOf(lines, header);
        Assert.True(table >= 0 && table + 1 < lines.Length, "Classification table header is missing.");
        var rows = new List<ClassificationRow>();
        foreach (var line in lines.Skip(table + 2).TakeWhile(line => !string.IsNullOrWhiteSpace(line)))
        {
            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            Assert.Equal(8, cells.Length);
            Assert.Empty(cells[0]);
            Assert.Empty(cells[^1]);
            foreach (var cell in cells[1..^1])
                Assert.False(string.IsNullOrWhiteSpace(cell), $"Classification cell is empty in {line}");
            Assert.Contains(cells[5], new[] { Ordinary, BreakawayRequired, HostToolRequired });
            rows.Add(new(cells[1].Trim('`'), cells[3].Trim('`'), cells[5], cells[6]));
        }

        Assert.NotEmpty(rows);
        return rows;
    }

    internal static IEnumerable<(Type Class, MethodInfo Method, FactAttribute Fact)> DiscoverTests() =>
        from assembly in new[] { RootAssembly, ConductorAssembly.Value }
        from type in assembly.GetTypes()
        where !type.IsAbstract
        from method in type.GetMethods()
        let fact = method.GetCustomAttribute<FactAttribute>(inherit: true)
        where fact is not null
        select (type, method, fact);

    internal static bool HasHostOnlyCollection(Type type) =>
        type.GetCustomAttribute<CollectionAttribute>(inherit: true)?.Name == HostOnly;

    private static void ValidateClassification(
        IReadOnlyList<ClassificationRow> rows,
        IReadOnlyList<(Type Class, MethodInfo Method, FactAttribute Fact)> tests)
    {
        var byTest = rows.ToLookup(row => (row.CurrentClass, row.Test));
        var discovered = tests.ToLookup(test => (test.Class.FullName!, test.Method.Name));
        foreach (var test in tests.Where(test => HasHostOnlyCollection(test.Class)))
            Assert.Single(byTest[(test.Class.FullName!, test.Method.Name)]);

        foreach (var row in rows)
        {
            Assert.Single(byTest[(row.CurrentClass, row.Test)]);
            var test = Assert.Single(discovered[(row.CurrentClass, row.Test)]);
            Assert.Equal(row.Verdict != Ordinary, HasHostOnlyCollection(test.Class));
        }
    }

    private static bool DependsOnBreakaway(Type testClass, MethodInfo method, FactAttribute fact)
    {
        var conditionType = fact.SkipType ?? testClass;
        foreach (var conditionName in new[] { fact.SkipUnless, fact.SkipWhen }.OfType<string>())
        {
            var getter = conditionType
                .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .SingleOrDefault(property => property.Name == conditionName)?.GetMethod;
            if (getter is not null && UsesBreakawayProbe(getter))
                return true;
        }

        return UsesBreakawayProbe(method);
    }

    private static bool UsesBreakawayProbe(MethodBase method)
    {
        var visited = new HashSet<MethodBase>();
        var pending = new Stack<MethodBase>();
        pending.Push(method);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
                continue;
            if (current.DeclaringType == typeof(BreakawayJobProbe) ||
                (current.DeclaringType == typeof(ConductorLoopHandoffTestConditions) &&
                 current.Name == "get_" + nameof(ConductorLoopHandoffTestConditions.IsWindowsBreakawayPermitted)))
                return true;

            if (current.DeclaringType?.Assembly == RootAssembly || current.DeclaringType?.Assembly == ConductorAssembly.Value)
            {
                foreach (var target in ReferencedMethods(current))
                    pending.Push(target);
            }
        }

        return false;
    }

    private static IEnumerable<MethodBase> ReferencedMethods(MethodBase method)
    {
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } bytes)
            yield break;

        for (var offset = 0; offset < bytes.Length;)
        {
            var code = (ushort)bytes[offset++];
            if (code == 0xfe)
                code = (ushort)(0xfe00 | bytes[offset++]);

            var operand = Opcodes[code].OperandType;
            if (operand == OperandType.InlineMethod)
            {
                yield return method.Module.ResolveMethod(BitConverter.ToInt32(bytes, offset),
                    method.DeclaringType?.GetGenericArguments(), method.IsGenericMethod ? method.GetGenericArguments() : null)!;
            }

            offset += operand switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => sizeof(int) * (1 + BitConverter.ToInt32(bytes, offset)),
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod
                    or OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok
                    or OperandType.InlineType or OperandType.ShortInlineR => 4,
                _ => throw new InvalidOperationException($"Unsupported IL operand {operand} in {method}.")
            };
        }
    }

    private static bool CheckBreakawayViaHelper() => CheckBreakaway();

    private static bool CheckBreakaway() => BreakawayJobProbe.CanCreateBreakawayChild().IsPermitted;

    private static bool OrdinaryBody() => OperatingSystem.IsWindows();

    internal sealed record ClassificationRow(string Test, string CurrentClass, string Verdict, string CurrentExecution);
}

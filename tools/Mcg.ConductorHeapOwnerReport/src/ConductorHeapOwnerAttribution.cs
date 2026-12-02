using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Mcg.ConductorHeapOwnerReport;

public sealed class ConductorHeapOwnerAttribution(IHeapGraphReader reader)
{
    private const string Shared = "shared (synthetic root)";
    private const string Roslyn = "Roslyn syntax";
    private const string TerminalGoals = "full goal snapshots (terminal)";
    private const string ActiveGoals = "full goal snapshots (non-terminal)";

    internal static bool IsGoalType(string name) =>
        name is "Mcg.AgentOrchestrator.Core.Goal" or "Mcg.AgentOrchestrator.Core.GoalSnapshot";

    public string Report(string path, int top, string? sha256 = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(top);
        HeapGraph graph = reader.Read(path);
        var tree = new HeapDominatorTree(graph);
        int root = tree.SyntheticRoot;
        var rows = new Dictionary<string, (long Bytes, int Objects)>(StringComparer.Ordinal);
        var strings = new Dictionary<string, (long Bytes, int Objects)>(StringComparer.Ordinal);
        var syntaxRetainers = new Dictionary<string, (long Bytes, int Objects)>(StringComparer.Ordinal);
        var duplicateGroups = new Dictionary<string, DuplicateStringGroup>(StringComparer.Ordinal);
        var graphRootIds = graph.Roots.Order().ToArray();
        var rootTypes = new string?[root + 1];
        var closestOwners = new string?[root + 1];
        var ancestorCategories = new byte[root + 1];

        foreach (int id in tree.Order.AsSpan(1))
        {
            HeapObject node = graph.Objects[id];
            int parent = tree.Parent[id];
            byte categories = ancestorCategories[parent];
            rootTypes[id] = rootTypes[parent];
            closestOwners[id] = closestOwners[parent];
            if (parent == root)
            {
                rootTypes[id] = Array.BinarySearch(graphRootIds, id) >= 0 ? node.TypeName : null;
                closestOwners[id] = rootTypes[id];
                Add(rows, rootTypes[id] ?? Shared, tree.RetainedBytes[id], tree.RetainedObjects[id]);
            }

            (string? category, byte mask) = Category(node, graph.HasStringContents);
            if (category is not null)
            {
                closestOwners[id] = category;
                if ((categories & mask) == 0)
                    Add(rows, category, tree.RetainedBytes[id], tree.RetainedObjects[id]);
                categories |= mask;
                if (category == Roslyn && (parent == root || !IsSyntax(graph.Objects[parent].TypeName)))
                    Add(syntaxRetainers, parent == root ? Shared : graph.Objects[parent].TypeName,
                        tree.RetainedBytes[id], tree.RetainedObjects[id]);
            }

            ancestorCategories[id] = categories;
            if (node.TypeName == "System.String")
            {
                Add(strings, rootTypes[id] ?? Shared, node.ShallowBytes, 1);
                if (graph.HasStringContents)
                {
                    string value = node.StringContents ?? throw new InvalidDataException("The heap graph is missing string contents.");
                    string owner = closestOwners[id] ?? Shared;
                    if (duplicateGroups.TryGetValue(value, out DuplicateStringGroup? group))
                        group.Add(node.ShallowBytes, owner);
                    else
                        duplicateGroups.Add(value, new DuplicateStringGroup(node.ShallowBytes, owner));
                }
            }
        }

        var report = new StringBuilder();
        void Line(FormattableString line) => report.Append(line.ToString(CultureInfo.InvariantCulture)).Append('\n');
        Line($"Conductor heap owner report");
        if (sha256 is not null)
            Line($"Input SHA-256: {sha256}");
        Line($"Graph objects: {graph.Objects.Length}");
        Line($"Reachable bytes: {tree.RetainedBytes[root]}");
        Line($"Reachable objects: {tree.RetainedObjects[root]}");
        if (graph.IsSampled)
            Line($"This gcdump was sampled. Retained sizes describe the recorded graph without applying sampling multipliers.");
        Line($"Owner rows may overlap across categories.");
        Line($"Retained bytes\tRetained objects\tOwner");
        foreach (var row in Ranked(rows).Take(top))
            Line($"{row.Value.Bytes}\t{row.Value.Objects}\t{row.Key}");

        Line($"String bytes\tString objects\tRoot type (ranked by retained bytes)");
        foreach (var row in Ranked(rows).Where(row => strings.ContainsKey(row.Key)).Take(top))
        {
            var total = strings[row.Key];
            Line($"{total.Bytes}\t{total.Objects}\t{row.Key}");
        }

        if (syntaxRetainers.Count > 0)
        {
            Line($"Retained bytes\tRetained objects\tImmediate non-syntax dominator type");
            foreach (var row in Ranked(syntaxRetainers).Take(top))
                Line($"{row.Value.Bytes}\t{row.Value.Objects}\t{row.Key}");
        }

        if (!graph.HasStringContents)
        {
            Line($"Duplicate strings: unavailable (gcdump has no string contents).");
            return report.ToString();
        }

        var groups = duplicateGroups.Where(pair => pair.Value.RedundantInstances > 0)
            .OrderByDescending(pair => pair.Value.RedundantBytes).ThenBy(pair => pair.Key, StringComparer.Ordinal);
        Line($"Duplicate string redundant instances: {groups.Sum(pair => (long)pair.Value.RedundantInstances)}");
        Line($"Duplicate string redundant bytes: {groups.Sum(pair => pair.Value.RedundantBytes)}");
        Line($"Redundant bytes\tRedundant instances\tText (up to 80 characters)\tOwners");
        foreach (var pair in groups.Take(20))
        {
            string text = JsonSerializer.Serialize(pair.Key[..Math.Min(pair.Key.Length, 80)]);
            var group = pair.Value;
            Line($"{group.RedundantBytes}\t{group.RedundantInstances}\t{text}\t{string.Join(", ", group.Owners)}");
        }

        return report.ToString();
    }

    private static (string? Name, byte Mask) Category(HeapObject node, bool hasContents)
    {
        if (IsGoalType(node.TypeName))
            return node.GoalRetention switch
            {
                GoalRetention.Terminal => (TerminalGoals, 1),
                GoalRetention.NonTerminal => (ActiveGoals, 2),
                GoalRetention.MetadataOnly => (null, 0),
                _ => (hasContents ? "full goal snapshots (unknown status)" : "goal snapshots (status not in gcdump)", 4)
            };

        return IsSyntax(node.TypeName) ? (Roslyn, (byte)8) : (null, (byte)0);
    }

    private static bool IsSyntax(string name) =>
        name.StartsWith("Microsoft.CodeAnalysis.", StringComparison.Ordinal) && name.Contains("Syntax", StringComparison.Ordinal);

    private static IOrderedEnumerable<KeyValuePair<string, (long Bytes, int Objects)>> Ranked(
        Dictionary<string, (long Bytes, int Objects)> rows) =>
        rows.OrderByDescending(row => row.Value.Bytes).ThenBy(row => row.Key, StringComparer.Ordinal);

    private static void Add(Dictionary<string, (long Bytes, int Objects)> rows, string name, long bytes, int objects)
    {
        rows.TryGetValue(name, out var previous);
        rows[name] = (checked(previous.Bytes + bytes), checked(previous.Objects + objects));
    }
}

using Microsoft.Diagnostics.Runtime;

namespace Mcg.ConductorHeapOwnerReport;

internal sealed class ClrMdHeapGraphReader : IHeapGraphReader
{
    public HeapGraph Read(string path)
    {
        using var dump = new ClrMdDump(path);
        ClrHeap heap = dump.Runtime.Heap;
        // Visit from strong roots. Dependent handles are emitted by ClrMD as edges
        // from their live primary object, so an otherwise weak target is never a root.
        var ids = new Dictionary<ulong, int>();
        var pending = new List<ClrObject>();
        int GetId(ClrObject obj)
        {
            if (ids.TryGetValue(obj.Address, out int id))
                return id;
            if (!obj.IsValid || obj.Type is null || obj.Type.IsFree)
                throw new InvalidDataException("The dump contains an unreadable retaining object.");
            id = pending.Count;
            ids.Add(obj.Address, id);
            pending.Add(obj);
            return id;
        }

        int[] roots = heap.EnumerateRoots().Select(root => GetId(root.Object)).Distinct().ToArray();
        var objects = new List<HeapObject>();
        var edges = new List<int>();
        for (int i = 0; i < pending.Count; i++)
        {
            ClrObject obj = pending[i];
            string name = obj.Type!.Name ?? throw new InvalidDataException("The dump contains an unnamed object type.");
            string? contents = null;
            if (obj.Type.IsString)
                contents = obj.AsString(int.MaxValue) ?? throw new InvalidDataException("A string could not be read from the dump.");

            int start = edges.Count;
            foreach (ClrObject child in obj.EnumerateReferences())
                edges.Add(GetId(child));
            objects.Add(new HeapObject(name, checked((long)obj.Size), start, edges.Count - start, contents, ReadGoalRetention(obj, name)));
        }

        return new HeapGraph(objects.ToArray(), edges.ToArray(), roots, HasStringContents: true);
    }

    private static GoalRetention ReadGoalRetention(ClrObject obj, string name)
    {
        if (!ConductorHeapOwnerAttribution.IsGoalType(name))
            return GoalRetention.Unknown;
        if (obj.TryReadField("<IsMetadataOnly>k__BackingField", out bool metadataOnly) && metadataOnly)
            return GoalRetention.MetadataOnly;
        if (!obj.TryReadField("<Status>k__BackingField", out int status) || status is < 0 or > 10)
            return GoalRetention.Unknown;

        // Mcg.AgentOrchestrator.Core.GoalStatus values. The reader loads no conductor assemblies.
        return status is 7 or 8 or 9 or 10 ? GoalRetention.Terminal : GoalRetention.NonTerminal;
    }
}

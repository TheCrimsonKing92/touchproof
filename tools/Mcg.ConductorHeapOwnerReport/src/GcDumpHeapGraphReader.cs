using Graphs;

namespace Mcg.ConductorHeapOwnerReport;

internal sealed class GcDumpHeapGraphReader : IHeapGraphReader
{
    public HeapGraph Read(string path)
    {
        var dump = new GCHeapDump(path);
        MemoryGraph graph = dump.MemoryGraph;
        int count = (int)graph.NodeIndexLimit;
        var node = graph.AllocNodeStorage();
        var type = graph.AllocTypeNodeStorage();
        var names = new string[(int)graph.NodeTypeIndexLimit];
        var ids = new int[count];
        Array.Fill(ids, -1);

        string TypeName()
        {
            ref string name = ref names[(int)node.TypeIndex];
            if (name is null)
            {
                name = node.GetType(type).Name;
                // dotnet-gcdump appends a size bucket to some large objects.
                int sizeSuffix = name.LastIndexOf(" (Bytes > ", StringComparison.Ordinal);
                if (sizeSuffix >= 0 && name.EndsWith(')'))
                    name = name[..sizeSuffix];
            }
            return name;
        }

        // dotnet-gcdump uses undecorated object names and bracketed, zero-byte root buckets.
        var roots = new HashSet<int>();
        var buckets = new HashSet<int>();
        var pending = new Stack<int>();
        pending.Push((int)graph.RootIndex);
        while (pending.TryPop(out int index))
        {
            graph.GetNode((NodeIndex)index, node);
            if (node.Size == 0 && TypeName().StartsWith('['))
            {
                if (!buckets.Add(index))
                    continue;
                for (var child = node.GetFirstChildIndex(); child != NodeIndex.Invalid; child = node.GetNextChildIndex())
                    pending.Push((int)child);
            }
            else
            {
                roots.Add(index);
            }
        }

        int objectCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (!buckets.Contains(i))
                ids[i] = objectCount++;
        }

        var objects = new HeapObject[objectCount];
        var edges = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int id = ids[i];
            if (id < 0)
                continue;
            graph.GetNode((NodeIndex)i, node);
            int start = edges.Count;
            for (var child = node.GetFirstChildIndex(); child != NodeIndex.Invalid; child = node.GetNextChildIndex())
                edges.Add(ids[(int)child]);
            objects[id] = new HeapObject(TypeName(), node.Size, start, edges.Count - start);
        }

        bool sampled = dump.AverageCountMultiplier > 1 || dump.AverageSizeMultiplier > 1 ||
            (dump.CountMultipliersByType?.Any(value => value > 1) ?? false);
        return new HeapGraph(objects, edges.ToArray(), roots.Order().Select(id => ids[id]).ToArray(), IsSampled: sampled);
    }
}

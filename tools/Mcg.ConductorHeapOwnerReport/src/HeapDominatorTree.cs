namespace Mcg.ConductorHeapOwnerReport;

internal sealed class HeapDominatorTree
{
    public int SyntheticRoot { get; }
    public int[] Order { get; }
    public int[] Parent { get; }
    public long[] RetainedBytes { get; }
    public int[] RetainedObjects { get; }

    public HeapDominatorTree(HeapGraph graph)
    {
        graph.Validate();
        SyntheticRoot = graph.Objects.Length;
        int length = SyntheticRoot + 1;
        Order = ReversePostorder(graph, SyntheticRoot);
        var ranks = new int[length];
        for (int i = 0; i < Order.Length; i++)
            ranks[Order[i]] = i;

        var incomingEnd = new int[length + 1];
        foreach (int node in Order)
        {
            foreach (int child in Children(graph, node, SyntheticRoot))
                incomingEnd[child + 1]++;
        }

        for (int i = 1; i < incomingEnd.Length; i++)
            incomingEnd[i] += incomingEnd[i - 1];
        var incoming = new int[incomingEnd[^1]];
        var cursor = (int[])incomingEnd.Clone();
        foreach (int node in Order)
        {
            foreach (int child in Children(graph, node, SyntheticRoot))
                incoming[cursor[child]++] = node;
        }

        // Cooper–Harvey–Kennedy. Every reachable node has a processed predecessor
        // on the first pass. Later passes incorporate back edges and irreducible cycles.
        Parent = new int[length];
        Array.Fill(Parent, -1);
        Parent[SyntheticRoot] = SyntheticRoot;
        bool changed;
        do
        {
            changed = false;
            foreach (int node in Order.AsSpan(1))
            {
                int parent = -1;
                foreach (int predecessor in incoming.AsSpan(incomingEnd[node], incomingEnd[node + 1] - incomingEnd[node]))
                {
                    if (Parent[predecessor] != -1)
                        parent = parent == -1 ? predecessor : Intersect(parent, predecessor, ranks);
                }

                if (Parent[node] != parent)
                {
                    Parent[node] = parent;
                    changed = true;
                }
            }
        } while (changed);

        RetainedBytes = new long[length];
        RetainedObjects = new int[length];
        for (int i = Order.Length - 1; i > 0; i--)
        {
            int node = Order[i];
            int parent = Parent[node];
            RetainedBytes[node] = checked(RetainedBytes[node] + graph.Objects[node].ShallowBytes);
            RetainedObjects[node]++;
            RetainedBytes[parent] = checked(RetainedBytes[parent] + RetainedBytes[node]);
            RetainedObjects[parent] += RetainedObjects[node];
        }
    }

    private int Intersect(int left, int right, int[] ranks)
    {
        while (left != right)
        {
            while (ranks[left] > ranks[right])
                left = Parent[left];
            while (ranks[right] > ranks[left])
                right = Parent[right];
        }

        return left;
    }

    private static int[] ReversePostorder(HeapGraph graph, int root)
    {
        var seen = new bool[root + 1];
        var stack = new Stack<(int Node, int NextEdge)>();
        var postorder = new List<int>();
        seen[root] = true;
        stack.Push((root, 0));

        while (stack.TryPop(out var frame))
        {
            ReadOnlySpan<int> children = Children(graph, frame.Node, root);
            int edge = frame.NextEdge;
            while (edge < children.Length && seen[children[edge]])
                edge++;
            if (edge == children.Length)
            {
                postorder.Add(frame.Node);
                continue;
            }

            int child = children[edge];
            seen[child] = true;
            stack.Push((frame.Node, edge + 1));
            stack.Push((child, 0));
        }

        postorder.Reverse();
        return postorder.ToArray();
    }

    private static ReadOnlySpan<int> Children(HeapGraph graph, int node, int root) =>
        node == root ? graph.Roots : graph.Children(node);
}

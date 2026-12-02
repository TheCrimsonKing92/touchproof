namespace Mcg.ConductorHeapOwnerReport;

// Object identifiers are indices in Objects. References contains outgoing retaining edges,
// stored consecutively so a large heap need not allocate a separate array per object.
public sealed record HeapGraph(
    HeapObject[] Objects,
    int[] References,
    int[] Roots,
    bool HasStringContents = false,
    bool IsSampled = false)
{
    internal ReadOnlySpan<int> Children(int id) =>
        References.AsSpan(Objects[id].FirstReference, Objects[id].ReferenceCount);

    internal void Validate()
    {
        if (Roots.Length == 0 || Objects.Length == 0)
            throw new InvalidDataException("The heap graph has no retaining roots.");

        foreach (HeapObject node in Objects)
        {
            if (node.ShallowBytes < 0 || string.IsNullOrEmpty(node.TypeName) ||
                node.FirstReference < 0 || node.ReferenceCount < 0 ||
                node.FirstReference > References.Length - node.ReferenceCount)
                throw new InvalidDataException("The heap graph contains invalid object metadata.");
        }

        foreach (int child in References)
            ValidateId(child);
        foreach (int root in Roots)
            ValidateId(root);
    }

    private void ValidateId(int id)
    {
        if ((uint)id >= (uint)Objects.Length)
            throw new InvalidDataException("The heap graph contains an invalid object reference.");
    }
}

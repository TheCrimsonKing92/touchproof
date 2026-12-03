namespace Mcg.ConductorHeapOwnerReport.Tests;

internal sealed class SyntheticHeapGraphReader(HeapGraph graph) : IHeapGraphReader
{
    public HeapGraph Read(string path) => graph;
}

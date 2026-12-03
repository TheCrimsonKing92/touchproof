namespace Mcg.ConductorHeapOwnerReport;

public interface IHeapGraphReader
{
    HeapGraph Read(string path);
}

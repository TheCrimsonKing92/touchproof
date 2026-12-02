using Microsoft.Diagnostics.Runtime;

namespace Mcg.ConductorHeapOwnerReport;

internal sealed class ClrMdDump : IDisposable
{
    private readonly DirectoryInfo symbols;
    private readonly DataTarget target;
    public ClrRuntime Runtime { get; }

    public ClrMdDump(string path)
    {
        // Use a new caller-owned cache so this also works in isolated profiles.
        // Keep ClrMD's default Windows DAC signature verification enabled.
        symbols = Directory.CreateTempSubdirectory("mcg-heap-symbols-");
        try
        {
            target = DataTarget.LoadDump(path, new DataTargetOptions { SymbolCachePath = symbols.FullName });
            if (target.ClrVersions.Length != 1)
                throw new InvalidDataException("Expected a heap dump containing one .NET runtime.");
            Runtime = target.ClrVersions[0].CreateRuntime();
        }
        catch
        {
            target?.Dispose();
            symbols.Delete(recursive: true);
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            Runtime.Dispose();
            target.Dispose();
        }
        finally
        {
            symbols.Delete(recursive: true);
        }
    }
}

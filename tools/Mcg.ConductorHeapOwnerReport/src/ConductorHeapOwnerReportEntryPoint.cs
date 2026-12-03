using System.Security.Cryptography;

namespace Mcg.ConductorHeapOwnerReport;

public static class ConductorHeapOwnerReportEntryPoint
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        ConductorHeapOwnerReportArguments options;
        try
        {
            options = ConductorHeapOwnerReportArguments.Parse(args);
        }
        catch (ArgumentException ex)
        {
            error.Write($"Argument error: {ex.Message}\n");
            return 2;
        }

        if (options.Help)
        {
            output.Write("Usage:\n  heap DUMP-PATH [--top N]\n  native --pid N [--heap-dump]\n  --help\n");
            return 0;
        }

        string report;
        try
        {
            report = options.DumpPath is { } path
                ? ReportHeap(path, options.Top)
                : new ConductorNativeMemoryBreakdown().Report(options.Pid, options.HeapDump);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The dump libraries throw several exception types when a file cannot
            // be read. Convert runtime failures at the CLI boundary before writing rows.
            string input = options.DumpPath is null ? $"process {options.Pid}" : "heap file";
            error.Write($"Could not report on {input}: {ex.Message.Replace("\r", " ").Replace("\n", " ")}\n");
            return 1;
        }

        output.Write(report);
        return 0;
    }

    private static string ReportHeap(string path, int top)
    {
        using FileStream file = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[24];
        int read = file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        IHeapGraphReader reader;
        if (read == magic.Length && magic.SequenceEqual("\u0014\0\0\0!FastSerialization.1"u8))
            reader = new GcDumpHeapGraphReader();
        else if (read >= 4 && magic[..4].SequenceEqual("MDMP"u8))
            reader = new ClrMdHeapGraphReader();
        else
            throw new InvalidDataException("Unsupported or malformed dump. Expected a dotnet-gcdump file or a Windows heap minidump.");

        file.Position = 0;
        string hash = Convert.ToHexStringLower(SHA256.HashData(file));
        return new ConductorHeapOwnerAttribution(reader).Report(path, top, hash);
    }
}

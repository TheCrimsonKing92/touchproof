using System.Globalization;
using System.Text;
using Xunit;

namespace Mcg.ConductorHeapOwnerReport.Tests;

public sealed class ConductorHeapOwnerReportEntryPointTests
{
    [Fact]
    public void RanksOwnersAndProducesByteIdenticalOutputForRealGcDump()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "minimal-console.gcdump");
        string Run()
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            using var error = new StringWriter(CultureInfo.InvariantCulture);
            int exit = ConductorHeapOwnerReportEntryPoint.Run(["heap", path], output, error);
            Assert.True(exit == 0, error.ToString());
            Assert.Empty(error.ToString());
            return output.ToString();
        }

        string first = Run();
        Assert.Equal(Encoding.UTF8.GetBytes(first), Encoding.UTF8.GetBytes(Run()));
        Assert.DoesNotContain('\r', first);
        Assert.Contains("Duplicate strings: unavailable (gcdump has no string contents).", first, StringComparison.Ordinal);

        var lines = first.Split('\n');
        int start = Array.IndexOf(lines, "Retained bytes\tRetained objects\tOwner");
        Assert.True(start >= 0);
        var rows = lines.Skip(start + 1).TakeWhile(line => !line.StartsWith("String bytes", StringComparison.Ordinal))
            .Select(line => line.Split('\t'))
            .Select(fields => (Bytes: long.Parse(fields[0], CultureInfo.InvariantCulture), Owner: fields[2]))
            .ToArray();
        Assert.InRange(rows.Length, 2, 20);
        Assert.Equal(rows.OrderByDescending(row => row.Bytes).ThenBy(row => row.Owner, StringComparer.Ordinal).ToArray(), rows);
    }

    [Fact]
    public void RejectsMalformedDumpWithoutOwnerOutput()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "malformed");
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            using var error = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(1, ConductorHeapOwnerReportEntryPoint.Run(["heap", path], output, error));
            Assert.Empty(output.ToString());
            Assert.Contains("Unsupported or malformed dump", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Win32.SafeHandles;

public sealed class TreeOutputStoreStorageHealthTests
{
    [Theory]
    [InlineData(null, 3L, "ok")]
    [InlineData(null, TreeBuildOutputStoreBudget.DefaultMaxBytes + 1, "over")]
    [InlineData(3L, 3L, "ok")]
    [InlineData(0L, 3L, "over")]
    public void RegisteredTreeOutputStore_ReportsBytesFilesAndBudgetStatus(long? configuredBudget, long bytes, string status)
    {
        const string pattern = "tree-output-store";
        using var fixture = new RetentionReclaimFixture();
        var entry = Assert.Single(OrchestratorArtifactRegistry.ForStorageHealth(configuredBudget), entry => entry.Pattern == pattern);
        Assert.NotNull(entry.ExternalRoot);
        Assert.Equal(Path.Combine(DotnetBuildStorageLayout.CaptureStorageRoot().RootPath, pattern), entry.ExternalRoot());

        var root = Path.Combine(fixture.ExecutionDirectory, "build-storage", pattern);
        var repository = Directory.CreateDirectory(Path.Combine(root, "repo-hash"));
        WritePayload(Path.Combine(repository.FullName, "output.dll"), bytes);

        var report = StorageHealthMeasurement.Build(fixture.OrchestratorDirectory,
            [entry with { ExternalRoot = () => root }]);
        var row = Assert.Single(report.Classes);
        Assert.Equal(pattern, row.Pattern);
        Assert.Equal(bytes, row.Bytes);
        Assert.Equal(1L, row.Files);
        Assert.Equal(configuredBudget ?? TreeBuildOutputStoreBudget.DefaultMaxBytes, row.BudgetBytes);
        Assert.Equal(status, row.Status);
    }

    private static void WritePayload(string path, long bytes)
    {
        using var payload = File.Create(path);
        if (OperatingSystem.IsWindows() && bytes > TreeBuildOutputStoreBudget.DefaultMaxBytes)
        {
            const uint setSparse = 0x000900C4;
            Assert.True(DeviceIoControl(payload.SafeFileHandle, setSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero),
                $"Could not mark the fixture file sparse. Win32 error {Marshal.GetLastPInvokeError()}.");
        }
        payload.SetLength(bytes);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode, IntPtr input, int inputLength,
        IntPtr output, int outputLength, out uint bytesReturned, IntPtr overlapped);
}

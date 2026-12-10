using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Mcg.AgentOrchestrator.App.Orchestration;
using Xunit;

// Parallel-safe: the junction, ACL and all files are confined to a private temp tree.
public sealed class StorageHealthMeasurementParityTests
{
    [Fact]
    public async Task MeasureMatchesReferenceForNestedTreeAndRootKinds()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows junctions and directory ACLs.");
        if (!OperatingSystem.IsWindows()) return;

        var root = Directory.CreateTempSubdirectory();
        try
        {
            var measured = root.CreateSubdirectory("measured").FullName;
            var first = Path.Combine(measured, "n1");
            var second = Path.Combine(first, "n2");
            var third = Path.Combine(second, "n3");
            Directory.CreateDirectory(third);

            var payload = Path.Combine(measured, "a.bin");
            File.WriteAllBytes(payload, new byte[7]);
            File.SetAttributes(payload, FileAttributes.Hidden | FileAttributes.System);
            var empty = Path.Combine(measured, "empty0.bin");
            File.WriteAllBytes(empty, []);
            File.WriteAllBytes(Path.Combine(first, "b.bin"), new byte[11]);
            File.WriteAllBytes(Path.Combine(second, "c.bin"), new byte[13]);
            File.WriteAllBytes(Path.Combine(second, "empty1.bin"), []);
            File.WriteAllBytes(Path.Combine(third, "d.bin"), new byte[17]);

            var denied = Directory.CreateDirectory(Path.Combine(measured, "denied"));
            File.WriteAllBytes(Path.Combine(denied.FullName, "hidden.bin"), new byte[19]);
            var outside = root.CreateSubdirectory("outside").FullName;
            File.WriteAllBytes(Path.Combine(outside, "big.bin"), new byte[1000]);
            File.WriteAllBytes(Path.Combine(outside, "more.bin"), new byte[5]);
            var link = Path.Combine(measured, "link");
            await CreateJunction(link, outside);
            try
            {
                Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
                Assert.Equal(1000L, new FileInfo(Path.Combine(link, "big.bin")).Length);
                AssertParity(outside, (1005, 2), addedUnreadable: 0);

                var access = denied.GetAccessControl(AccessControlSections.Access);
                var original = access.GetSecurityDescriptorBinaryForm();
                using var identity = WindowsIdentity.GetCurrent();
                access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory,
                    AccessControlType.Deny));
                try
                {
                    denied.SetAccessControl(access);
                    Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(denied.FullName));

                    AssertParity(measured, (48, 6), addedUnreadable: 1);
                    AssertParity(denied.FullName, (0, 0), addedUnreadable: 1);
                    AssertParity(payload, (7, 1), addedUnreadable: 0);
                    AssertParity(empty, (0, 1), addedUnreadable: 0);
                    AssertParity(link, (0, 0), addedUnreadable: 0);
                    AssertParity(Path.Combine(measured, "missing"), (0, 0), addedUnreadable: 1);
                    AssertParity(first, (41, 4), addedUnreadable: 0);
                }
                finally
                {
                    access.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
                    denied.SetAccessControl(access);
                }
            }
            finally
            {
                Directory.Delete(link);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void AssertParity(string path, (long Bytes, long Files) expected, long addedUnreadable)
    {
        const long initialUnreadable = 5;
        long referenceUnreadable = initialUnreadable;
        long actualUnreadable = initialUnreadable;
        var reference = ReferenceMeasure(path, ref referenceUnreadable);
        var actual = StorageHealthMeasurement.Measure(path, ref actualUnreadable);

        Assert.Equal((expected, initialUnreadable + addedUnreadable), (reference, referenceUnreadable));
        Assert.Equal((reference, referenceUnreadable), (actual, actualUnreadable));
    }

    internal static async Task CreateJunction(string link, string target)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = Path.GetDirectoryName(target)!,
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.Environment.Clear();
        startInfo.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        using var process = Process.Start(startInfo)!;
        var cancellationToken = TestContext.Current.CancellationToken;
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("The junction creation process did not exit.", ex);
        }
        Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
    }

    private static (long Bytes, long Files) ReferenceMeasure(string path, ref long unreadable)
    {
        long bytes = 0;
        long files = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var current))
        {
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    foreach (var child in ReferenceChildren(current, ref unreadable)) pending.Push(child);
                }
                else { bytes += new FileInfo(current).Length; files++; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable++; }
        }
        return (bytes, files);
    }

    private static string[] ReferenceChildren(string directory, ref long unreadable)
    {
        try
        {
            return Directory.GetFileSystemEntries(directory, "*", new EnumerationOptions
            { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable++; return []; }
    }
}

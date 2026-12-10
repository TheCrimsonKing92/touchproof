using System.Security.AccessControl;
using System.Security.Principal;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: all files, ACLs, and the junction belong to a private temp tree.
public sealed class DirectorySizeWalkerParityTests
{
    [Fact]
    public async Task Measure_NestedTreeWithJunctionAndDeniedDirectory_MatchesPerEntryReference()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows junctions and directory ACLs.");
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Directory.CreateTempSubdirectory("size-walker-parity-");
        try
        {
            var root = fixture.CreateSubdirectory("tree");
            var nested = root.CreateSubdirectory("nested");
            var deep = nested.CreateSubdirectory("deep");
            var denied = root.CreateSubdirectory("denied");
            var outside = fixture.CreateSubdirectory("outside");
            File.WriteAllBytes(Path.Combine(root.FullName, "root.bin"), new byte[7]);
            var hidden = Path.Combine(nested.FullName, "hidden.bin");
            File.WriteAllBytes(hidden, new byte[11]);
            File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
            File.WriteAllBytes(Path.Combine(deep.FullName, "empty.bin"), []);
            File.WriteAllBytes(Path.Combine(denied.FullName, "unreadable.bin"), new byte[23]);
            File.WriteAllBytes(Path.Combine(outside.FullName, "outside.bin"), new byte[101]);

            var junction = Path.Combine(root.FullName, "junction");
            await StorageHealthMeasurementParityTests.CreateJunction(junction, outside.FullName);
            try
            {
                Assert.True(File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint));
                Assert.True(File.Exists(Path.Combine(junction, "outside.bin")));
                AssertParity(root.FullName, new(41, true, 4));

                var access = denied.GetAccessControl(AccessControlSections.Access);
                var original = access.GetSecurityDescriptorBinaryForm();
                using var identity = WindowsIdentity.GetCurrent();
                access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory,
                    AccessControlType.Deny));
                try
                {
                    denied.SetAccessControl(access);
                    Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(denied.FullName));
                    AssertParity(root.FullName, new(18, false, 3));
                    AssertParity(nested.FullName, new(11, true, 2));
                    AssertParity(junction, new(0, true, 0));
                    AssertParity(denied.FullName, new(null, false));
                }
                finally
                {
                    access.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
                    denied.SetAccessControl(access);
                }
            }
            finally
            {
                Directory.Delete(junction);
            }
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    private static void AssertParity(string root, TerminalBuildRootRetainedBytes.Measurement expected)
    {
        var reference = MeasurePerEntry(root);
        Assert.Equal(expected, reference);

        var actual = DirectorySizeWalker.Default.MeasureDirectory(root);
        Assert.Equal((reference.Bytes ?? 0, reference.Files ?? 0, reference.Complete),
            (actual.Bytes, actual.Files, actual.Complete));
        Assert.Equal(reference, TerminalBuildRootRetainedBytes.Measure(root));
    }

    // The former retained-byte walk, with a file counter for comparison with the shared walker.
    private static TerminalBuildRootRetainedBytes.Measurement MeasurePerEntry(string root)
    {
        long bytes = 0, files = 0;
        var complete = true;
        var observed = false;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                        else
                        {
                            bytes = checked(bytes + new FileInfo(entry).Length);
                            files++;
                            observed = true;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        complete = false;
                    }
                }
                observed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                complete = false;
            }
        }
        return observed || complete ? new(bytes, complete, files) : new(null, false);
    }
}

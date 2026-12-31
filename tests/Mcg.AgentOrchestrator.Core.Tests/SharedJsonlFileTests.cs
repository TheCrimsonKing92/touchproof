using Mcg.AgentOrchestrator.Core;

public sealed class SharedJsonlFileTests
{
    [Xunit.Fact]
    public void OpenWithShareRetry_ReleasedHandleReturnsUsableStream()
    {
        var root = CreateTempDirectory();
        try
        {
            var path = CreateJournalPath(root);
            using var holder = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var retries = new List<int>();
            using var stream = SharedJsonlFile.OpenWithShareRetry(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, retry =>
                {
                    retries.Add(retry);
                    holder.Dispose();
                });

            Assert.Equal(new[] { 1 }, retries);
            stream.WriteByte(42);
            stream.Position = 0;
            Assert.Equal(42, stream.ReadByte());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void OpenWithShareRetry_PersistentViolationThrowsAfterRetryLimit()
    {
        var root = CreateTempDirectory();
        try
        {
            var path = CreateJournalPath(root);
            using var holder = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var retries = new List<int>();

            Assert.Throws<IOException>(() =>
            {
                using var stream = SharedJsonlFile.OpenWithShareRetry(
                    path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, retries.Add);
            });
            Assert.Equal(Enumerable.Range(1, SharedJsonlFile.MaximumShareViolationRetries), retries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void TryAppendLine_MissingParentDirectory_CreatesDirectoryAndAppends()
    {
        var root = CreateTempDirectory();
        try
        {
            var path = Path.Combine(root, "logs", "events.jsonl");

            Assert.True(SharedJsonlFile.TryAppendLine(path, "first"));
            Assert.Equal("first" + Environment.NewLine, File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void TryAppendLine_TwoAppends_PreservesOrder()
    {
        var root = CreateTempDirectory();
        try
        {
            var path = CreateJournalPath(root);

            Assert.True(SharedJsonlFile.TryAppendLine(path, "first"));
            Assert.True(SharedJsonlFile.TryAppendLine(path, "second"));
            Assert.Equal(new[] { "first", "second" }, File.ReadAllLines(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void TryAppendLine_DirectoryPath_ReturnsFalseWithoutThrowing()
    {
        var root = CreateTempDirectory();
        try
        {
            Assert.False(SharedJsonlFile.TryAppendLine(root, "first"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void ReadAllLines_AppenderIsOpen_ReturnsCompleteLines()
    {
        var root = CreateTempDirectory();
        var path = CreateJournalPath(root);
        try
        {
            using var heldWriter = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read);
            WriteRecord(heldWriter, "first");

            Assert.Equal(new[] { "first" }, SharedJsonlFile.ReadAllLines(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void SharedJsonlFile_AppendUnderShareViolation_PreservesBothRecordsInOrder()
    {
        var root = CreateTempDirectory();
        var path = CreateJournalPath(root);
        FileStream? heldWriter = null;
        try
        {
            heldWriter = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read | FileShare.Delete);
            WriteRecord(heldWriter, "first");

            SharedJsonlFile.AppendLine(path, "second", retryNumber =>
            {
                Assert.Equal(1, retryNumber);
                heldWriter!.Dispose();
                heldWriter = null;
            });

            Assert.Equal(new[] { "first", "second" }, File.ReadAllLines(path));
        }
        finally
        {
            heldWriter?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void AppendLines_ShareViolation_PreservesAllRecords()
    {
        var root = CreateTempDirectory();
        var path = CreateJournalPath(root);
        FileStream? heldWriter = null;
        try
        {
            heldWriter = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read | FileShare.Delete);
            WriteRecord(heldWriter, "first");

            SharedJsonlFile.AppendLines(path, ["second", "third"], retryNumber =>
            {
                Assert.Equal(1, retryNumber);
                heldWriter!.Dispose();
                heldWriter = null;
            });

            Assert.Equal(new[] { "first", "second", "third" }, File.ReadAllLines(path));
        }
        finally
        {
            heldWriter?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void SharedJsonlFile_PersistentShareViolation_ThrowsAfterBound()
    {
        var root = CreateTempDirectory();
        var path = CreateJournalPath(root);
        try
        {
            using var heldWriter = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read | FileShare.Delete);
            var retries = 0;

            Assert.Throws<IOException>(() =>
                SharedJsonlFile.AppendLine(path, "blocked", _ => retries++));

            Assert.Equal(SharedJsonlFile.MaximumShareViolationRetries, retries);
            Assert.Equal(0L, heldWriter.Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void SharedJsonlFile_AppendToDirectoryPath_SurfacesWithoutRetry()
    {
        var root = CreateTempDirectory();
        var retries = 0;
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                SharedJsonlFile.AppendLine(root, "blocked", _ => retries++));

            Assert.Equal(0, retries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact]
    public void SharedJsonlFile_MissingParentDirectory_SurfacesDirectoryNotFound()
    {
        var root = CreateTempDirectory();
        var path = Path.Combine(root, "missing", "goal.jsonl");
        var retries = 0;
        try
        {
            Assert.Throws<DirectoryNotFoundException>(() =>
                SharedJsonlFile.AppendLine(path, "blocked", _ => retries++));

            Assert.Equal(0, retries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "mcg-shared-jsonl", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateJournalPath(string root)
    {
        var directory = Path.Combine(root, ".orchestrator", "goal-operations");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{Guid.NewGuid():N}.jsonl");
    }

    private static void WriteRecord(FileStream stream, string record)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(record + Environment.NewLine);
        stream.Write(bytes);
        stream.Flush();
    }
}

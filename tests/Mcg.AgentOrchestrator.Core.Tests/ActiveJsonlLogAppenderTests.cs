using Mcg.AgentOrchestrator.Core;

public sealed class ActiveJsonlLogAppenderTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public void Dispose() => File.Delete(_path);

    [Xunit.Fact]
    public void AppendLine_MissingFile_CreatesFileWithSuppliedLine()
    {
        ActiveJsonlLogAppender.AppendLine(_path, "new\r\n", _ => false);

        Assert.Equal("new\r\n", File.ReadAllText(_path));
    }

    [Xunit.Fact]
    public void AppendLine_CompleteUnterminatedEvent_SeparatesEvents()
    {
        File.WriteAllText(_path, "first", System.Text.Encoding.UTF8);

        ActiveJsonlLogAppender.AppendLine(_path, "second\n", fragment => fragment == "first");

        Assert.Equal("first\nsecond\n", File.ReadAllText(_path));
    }

    [Xunit.Fact]
    public void AppendLine_TornPartialLine_PreservesEarlierEvents()
    {
        File.WriteAllText(_path, "first\npart");

        ActiveJsonlLogAppender.AppendLine(_path, "second\n", fragment => fragment == "first");

        Assert.Equal("first\nsecond\n", File.ReadAllText(_path));
    }

    [Xunit.Fact]
    public void AppendLine_TransientShareViolation_RetriesAndAppendsOnce()
    {
        using var held = new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var retries = new List<int>();

        ActiveJsonlLogAppender.AppendLine(_path, "new\n", _ => false, retry =>
        {
            retries.Add(retry);
            held.Dispose();
        });

        Assert.Equal(new[] { 1 }, retries);
        Assert.Equal("new\n", File.ReadAllText(_path));
    }

    [Xunit.Fact]
    public void AppendLine_OnlyIncompleteFragment_KeepsNewLine()
    {
        File.WriteAllText(_path, "part");

        ActiveJsonlLogAppender.AppendLine(_path, "new\n", _ => false);

        Assert.Equal("new\n", File.ReadAllText(_path));
    }
}

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

// These tests use private writers and do not redirect process-wide stderr.
public sealed class AssemblyCleanupFailureDiagnosticTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsyncRethrowsOriginalExceptionAfterWritingSelectableLine(bool asynchronous)
    {
        const string message = "known \"quoted\" C:\\path\r\nsecond line";
        var original = new InvalidOperationException(message);
        using var stderr = new StringWriter();
        Func<ValueTask> cleanup = asynchronous
            ? () => ThrowKnownAsync(original)
            : () => { ThrowKnown(original); return ValueTask.CompletedTask; };

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AssemblyCleanupFailureDiagnostic.RunAsync("ProbeFixture", cleanup, stderr).AsTask());

        Assert.Same(original, thrown);
        Assert.Equal(message, thrown.Message);
        var output = stderr.ToString();
        using var reader = new StringReader(output);
        var line = reader.ReadLine();
        Assert.NotNull(line);
        Assert.Null(reader.ReadLine());
        Assert.StartsWith("assembly-temp-cleanup-failure ", line, StringComparison.Ordinal);
        Assert.Equal("ProbeFixture", ReadField(line, "fixture"));
        Assert.Equal(typeof(InvalidOperationException).FullName, ReadField(line, "exceptionType"));
        Assert.Equal(message, ReadField(line, "message"));

        var stackTrace = ReadField(line, "stackTrace");
        using var capturedTrace = new StringReader(stackTrace);
        using var thrownTrace = new StringReader(thrown.StackTrace!);
        var firstFrame = capturedTrace.ReadLine();
        Assert.NotNull(firstFrame);
        Assert.Contains(nameof(ThrowKnown), firstFrame, StringComparison.Ordinal);
        Assert.Equal(thrownTrace.ReadLine(), firstFrame);
        Assert.Equal(new[] { line }, AcceptanceAssemblyCleanupEvidence.SelectStderrLines(output, null));
    }

    [Fact]
    public async Task WriterFailureStillRethrowsOriginal()
    {
        var original = new InvalidOperationException("cleanup failed");
        using var stderr = new FailingWriter();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AssemblyCleanupFailureDiagnostic.RunAsync(
                "ProbeFixture", () => ValueTask.FromException(original), stderr).AsTask());

        Assert.Same(original, thrown);
        Assert.True(stderr.WriteAttempted);
    }

    internal static string ReadField(string line, string key)
    {
        var match = Regex.Match(line, $""" {Regex.Escape(key)}=("(?:[^"\\]|\\.)*")""");
        Assert.True(match.Success, $"Missing '{key}' field in cleanup diagnostic.");
        return JsonSerializer.Deserialize<string>(match.Groups[1].Value)!;
    }

    private static async ValueTask ThrowKnownAsync(Exception exception)
    {
        await Task.Yield();
        ThrowKnown(exception);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowKnown(Exception exception) => throw exception;

    private sealed class FailingWriter : StringWriter
    {
        public bool WriteAttempted { get; private set; }

        public override void WriteLine(string? value)
        {
            WriteAttempted = true;
            throw new IOException("stderr unavailable");
        }
    }
}

using System.Text.Json;

internal static class ManagedDiscoveryParseDiagnostics
{
    private const int StdoutExcerptLimit = 512;
    private const int StderrExcerptLimit = 4096;

    internal static JsonDocument Parse(MtpTestRunnerScriptTests.ProcessResult result, string parserInput)
    {
        try
        {
            return JsonDocument.Parse(parserInput);
        }
        catch (JsonException exception)
        {
            Assert.Fail(string.Join(Environment.NewLine,
                $"exitCode={result.ExitCode}",
                $"stdoutLength={result.Stdout.Length}",
                $"parserError={exception.Message}",
                $"rejectedLine={DescribeRejectedLine(parserInput.AsSpan(), exception.LineNumber)}",
                $"stdoutTail={FormatExcerpt(result.Stdout.AsSpan(), StdoutExcerptLimit, keepTail: true)}",
                $"stderr={FormatExcerpt(result.Stderr.AsSpan(), StderrExcerptLimit)}"));
            throw;
        }
    }

    private static string DescribeRejectedLine(ReadOnlySpan<char> parserInput, long? lineNumber)
    {
        if (parserInput.IsEmpty)
            return "<empty>";
        if (lineNumber is null or < 0)
            return "<unavailable>";

        // The JSON reader counts LF. A CR before LF belongs to the same terminator.
        for (long line = 0; line < lineNumber.Value; line++)
        {
            var newline = parserInput.IndexOf('\n');
            if (newline < 0)
                return "<unavailable>";
            parserInput = parserInput[(newline + 1)..];
        }

        var lineEnd = parserInput.IndexOf('\n');
        var rejectedLine = lineEnd < 0 ? parserInput : parserInput[..lineEnd];
        if (rejectedLine.EndsWith("\r", StringComparison.Ordinal))
            rejectedLine = rejectedLine[..^1];

        return FormatExcerpt(rejectedLine, StdoutExcerptLimit);
    }

    private static string FormatExcerpt(ReadOnlySpan<char> text, int limit, bool keepTail = false)
    {
        if (text.IsEmpty)
            return "<empty>";
        if (text.Length <= limit)
            return text.ToString();

        var excerpt = keepTail ? text[^limit..] : text[..limit];
        return $"{excerpt} (truncated from {text.Length} chars)";
    }
}

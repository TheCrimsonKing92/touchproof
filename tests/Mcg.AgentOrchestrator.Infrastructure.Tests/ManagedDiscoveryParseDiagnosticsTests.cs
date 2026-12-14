using Xunit.Sdk;
using static MtpTestRunnerScriptTests;

public sealed class ManagedDiscoveryParseDiagnosticsTests
{
    private const string ValidDiscoveryJson =
        """{"tests":[{"uid":"test-id","displayName":"Case","type":{"typeName":"Example.Tests","methodName":"Case"}}]}""";

    [Theory]
    [InlineData("\n", "")]
    [InlineData("\r\n", "\r\nAnother line")]
    public void ValidateManagedDiscovery_TrailingTextReportsTheRejectedLine(string newline, string remainingStdout)
    {
        var result = new ProcessResult(0, ValidDiscoveryJson + newline + "Warning: stray" + remainingStdout, "stderr-marker");

        var failure = Assert.Throws<FailException>(() => ValidateManagedDiscovery(result, allowEmpty: false));

        var fields = failure.Message.Split(Environment.NewLine);
        Assert.Contains("exitCode=0", fields);
        Assert.Contains($"stdoutLength={result.Stdout.Length}", fields);
        Assert.Contains("rejectedLine=Warning: stray", fields);
        Assert.Contains("stderr=stderr-marker", fields);
        Assert.Contains("is invalid after a single JSON value", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateManagedDiscovery_LongOutputReportsBoundedExcerpts()
    {
        const string warning = "Warning: stray ";
        var rejectedPrefix = warning + new string('a', 512 - warning.Length);
        var rejectedLine = rejectedPrefix + "-middle-" + new string('b', 600);
        var stdout = $" {ValidDiscoveryJson}\r\n{rejectedLine}  ";
        var stdoutTail = new string('b', 510) + "  ";
        var stderrPrefix = new string('s', 4096);
        var stderr = stderrPrefix + "-discarded-stderr-" + new string('t', 1000);
        var result = new ProcessResult(0, stdout, stderr);

        var failure = Assert.Throws<FailException>(() => ValidateManagedDiscovery(result, allowEmpty: false));

        var fields = failure.Message.Split(Environment.NewLine);
        Assert.Contains($"stdoutLength={stdout.Length}", fields);
        Assert.Contains($"rejectedLine={rejectedPrefix} (truncated from {rejectedLine.Length} chars)", fields);
        Assert.Contains($"stdoutTail={stdoutTail} (truncated from {stdout.Length} chars)", fields);
        Assert.Contains($"stderr={stderrPrefix} (truncated from {stderr.Length} chars)", fields);
        Assert.DoesNotContain("-discarded-stderr-", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateManagedDiscovery_PreservesRawControlCharactersInDescriptors()
    {
        const string stdout =
            "{\"tests\":[{\"uid\":\"test-id\",\"displayName\":\"Case\twith\u0007controls\",\"type\":{\"typeName\":\"Example.Tests\",\"methodName\":\"Case\"}}]}";
        var result = new ProcessResult(0, stdout, "");

        var descriptor = Assert.Single(ValidateManagedDiscovery(result, allowEmpty: false));

        Assert.Equal("test-id", descriptor.Uid);
        Assert.Equal("Case\twith\u0007controls", descriptor.DisplayName);
        Assert.Equal("Example.Tests", descriptor.TypeName);
        Assert.Equal("Case", descriptor.MethodName);
    }

    [Fact]
    public void ValidateManagedDiscovery_EmptyStdoutReportsStderr()
    {
        var result = new ProcessResult(0, "", "stderr-only-marker");

        var failure = Assert.Throws<FailException>(() => ValidateManagedDiscovery(result, allowEmpty: false));

        var fields = failure.Message.Split(Environment.NewLine);
        Assert.Contains("stdoutLength=0", fields);
        Assert.Contains("rejectedLine=<empty>", fields);
        Assert.Contains("stdoutTail=<empty>", fields);
        Assert.Contains("stderr=stderr-only-marker", fields);
    }
}

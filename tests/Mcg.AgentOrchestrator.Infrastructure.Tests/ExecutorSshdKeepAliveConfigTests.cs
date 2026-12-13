using Mcg.AgentOrchestrator.App.Orchestration;

public sealed class ExecutorSshdKeepAliveConfigTests
{
    [Theory]
    [InlineData("Port 22\r\n# end\r\n", "Port 22\r\n# end\r\nClientAliveInterval 30\r\nClientAliveCountMax 4\r\n")]
    [InlineData("#ClientAliveInterval 0\nPort 22\n  # ClientAliveCountMax 3", "ClientAliveInterval 30\nPort 22\nClientAliveCountMax 4")]
    [InlineData("ClientAliveCountMax 6\nPort 22\nClientAliveInterval 45\n", "ClientAliveCountMax 4\nPort 22\nClientAliveInterval 30\n")]
    [InlineData("Port 22\r\n\tmatch Group admins\n  ClientAliveInterval 120\r\n  ClientAliveCountMax 2", "Port 22\r\nClientAliveInterval 30\r\nClientAliveCountMax 4\r\n\tmatch Group admins\n  ClientAliveInterval 120\r\n  ClientAliveCountMax 2")]
    [InlineData("ClientAliveInterval 30\nClientAliveCountMax 4\n#ClientAliveInterval 0", "ClientAliveInterval 30\nClientAliveCountMax 4\n#ClientAliveInterval 0")]
    [InlineData("  clientaliveinterval=90\r\nPort 22\rClientAliveInterval 99\n# CLIENTALIVECOUNTMAX=8\nClientAliveCountMax=9\nClientAliveCountMax 3", "ClientAliveInterval 30\r\nPort 22\r# CLIENTALIVECOUNTMAX=8\nClientAliveCountMax 4")]
    [InlineData("", "ClientAliveInterval 30\r\nClientAliveCountMax 4")]
    [InlineData("Port 22", "Port 22\r\nClientAliveInterval 30\r\nClientAliveCountMax 4")]
    public void Apply_UpdatesOnlyGlobalDirectivesAndIsIdempotent(string original, string expected)
    {
        var result = ExecutorSshdKeepAliveConfig.Apply(original);

        Assert.Equal(expected, result);
        var globalLines = result.Split(["\r\n", "\r", "\n"], StringSplitOptions.None)
            .TakeWhile(line => !line.TrimStart().StartsWith("match ", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Single(globalLines, line => line.StartsWith("ClientAliveInterval ", StringComparison.OrdinalIgnoreCase));
        Assert.Single(globalLines, line => line.StartsWith("ClientAliveCountMax ", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(result, ExecutorSshdKeepAliveConfig.Apply(result));
    }
}

using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorExecutorToolsDeployTests;

public sealed class ConductorExecutorDiagnosticToolsEventTests
{
    private const string Header = "Package Id  Version  Commands\n------------------------------\n";
    private const string MissingStack = Header + "dotnet-dump 9.0.661903 dotnet-dump\n";
    private const string StackInstall = "dotnet tool install --global dotnet-stack --version 10.0.750501;";
    private const string StackFailure = "EXECUTOR_TOOLS_DEPLOY executor=one outcome=failed reason=diagnostic-tool-install-failed tool=dotnet-stack diagnostic_tools=none";

    [Fact]
    public async Task EqualDigestInstallsMissingStackAndEmitsOneEvent()
    {
        using var fixture = new Fixture { Deployed = Fixture.B, DiagnosticInventory = MissingStack };
        var repairs = new List<string>();
        var conductor = WithRepairs(fixture, repairs, _ => new(0, ""));

        await Run(conductor);

        Assert.Contains(StackInstall, Assert.Single(repairs));
        Assert.Equal(new[] { "read", "tool-list", "tool-repair" }, fixture.Calls);
        Assert.Equal("EXECUTOR_TOOLS_DEPLOY executor=one outcome=deployed diagnostic_tools=dotnet-stack@10.0.750501",
            Assert.Single(fixture.Events()));
        fixture.AssertFree();
    }

    [Theory]
    [InlineData(599, false)]
    [InlineData(600, true)]
    public async Task FailedInstallEmitsOneNamedEventAndRetriesOnlyAtTenMinutes(int elapsed, bool retry)
    {
        using var fixture = new Fixture { Deployed = Fixture.B, DiagnosticInventory = MissingStack };
        var repairs = new List<string>();
        var conductor = WithRepairs(fixture, repairs, _ => new(1, "") { Stderr = "remote error" });

        await Run(conductor);
        for (var pass = 0; pass < 3; pass++)
        {
            fixture.Clock.Advance(TimeSpan.FromMinutes(2));
            await Run(conductor);
        }

        Assert.Contains(StackInstall, Assert.Single(repairs));
        Assert.Equal(StackFailure, Assert.Single(fixture.Events()));
        Assert.Equal(4, fixture.Calls.Count(call => call == "tool-list"));

        fixture.Clock.Advance(TimeSpan.FromSeconds(elapsed - 360));
        await Run(conductor);

        Assert.Equal(5, fixture.Calls.Count(call => call == "tool-list"));
        Assert.Equal(retry ? 2 : 1, repairs.Count);
        Assert.All(repairs, repair => Assert.Contains(StackInstall, repair));
        Assert.Equal(retry ? new[] { StackFailure, StackFailure } : new[] { StackFailure }, fixture.Events());
        fixture.AssertFree();
    }

    [Fact]
    public async Task CooldownAllowsOtherRepairsAndClearsWhenTheFailedToolMatches()
    {
        using var fixture = new Fixture { Deployed = Fixture.B, DiagnosticInventory = MissingStack };
        var repairs = new List<string>();
        var conductor = WithRepairs(fixture, repairs, _ => new(repairs.Count == 1 ? 1 : 0, ""));

        await Run(conductor);
        fixture.DiagnosticInventory = Header;
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await Run(conductor);

        fixture.DiagnosticInventory = MissingStack + "dotnet-stack 10.0.750501 dotnet-stack\n";
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await Run(conductor);

        fixture.DiagnosticInventory = MissingStack;
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await Run(conductor);

        Assert.Collection(repairs, command => Assert.Contains(StackInstall, command),
            command => Assert.Contains("dotnet tool install --global dotnet-dump --version 9.0.661903;", command),
            command => Assert.Contains(StackInstall, command));
        Assert.Equal(new[]
        {
            StackFailure,
            "EXECUTOR_TOOLS_DEPLOY executor=one outcome=deployed diagnostic_tools=dotnet-dump@9.0.661903",
            "EXECUTOR_TOOLS_DEPLOY executor=one outcome=deployed diagnostic_tools=dotnet-stack@10.0.750501"
        }, fixture.Events());
    }

    [Fact]
    public async Task ToolFailureTakesPrecedenceOverScriptFailureAndKeepsAnotherToolsSuccess()
    {
        using var fixture = new Fixture { Failure = "remote-runner-busy", DiagnosticInventory = Header };
        var repairs = new List<string>();
        var conductor = WithRepairs(fixture, repairs, command => command.Contains(StackInstall, StringComparison.Ordinal)
            ? new(1, "") : new(0, ""));

        await Run(conductor);

        Assert.Collection(repairs, command => Assert.Contains(StackInstall, command),
            command => Assert.Contains("dotnet tool install --global dotnet-dump --version 9.0.661903;", command));
        var detail = Assert.Single(fixture.Events());
        Assert.StartsWith("EXECUTOR_TOOLS_DEPLOY executor=one outcome=failed reason=diagnostic-tool-install-failed tool=dotnet-stack", detail);
        Assert.Contains("detail=\"script-reason=remote-runner-busy\"", detail);
        Assert.EndsWith("diagnostic_tools=dotnet-dump@9.0.661903", detail);
    }

    [Fact]
    public async Task InvalidListReportsOnceWhileInventoryChecksContinue()
    {
        using var fixture = new Fixture { Deployed = Fixture.B, DiagnosticInventory = "unrecognized output" };
        var repairs = new List<string>();
        var conductor = WithRepairs(fixture, repairs, _ => new(0, ""));

        await Run(conductor);
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await Run(conductor);

        Assert.Empty(repairs);
        Assert.Equal(new[] { "read", "tool-list", "tool-list" }, fixture.Calls);
        Assert.Equal("EXECUTOR_TOOLS_DEPLOY executor=one outcome=failed reason=diagnostic-tool-list-failed detail=\"diagnostic-list=inventory-unparsable\" diagnostic_tools=none",
            Assert.Single(fixture.Events()));
    }

    [Fact]
    public async Task TimedOutTwiceEventCarriesRetryCommandEvidence()
    {
        using var fixture = new Fixture { Deployed = Fixture.B };
        const string line = "ssh: \"connection stalled\"";
        var conductor = WithTimeoutThen(fixture, new(255, "", TimedOut: true, Elapsed: TimeSpan.FromMinutes(2),
            ChildProcessId: 42, Stderr: " \r\n\n" + line + "\r\nignored"));

        await Run(conductor);

        Assert.Equal(new[] { "read", "tool-list", "tool-list" }, fixture.Calls);
        var detail = "diagnostic-list=timed-out elapsed_ms=120000 started=true exit=255 stderr=" + JsonSerializer.Serialize(line);
        Assert.Equal("EXECUTOR_TOOLS_DEPLOY executor=one outcome=failed reason=diagnostic-tool-list-failed detail=" +
            JsonSerializer.Serialize(detail) + " diagnostic_tools=none", Assert.Single(fixture.Events()));
    }

    [Fact]
    public async Task RecoveredTimedOutListWritesDeployedEventWithoutFailure()
    {
        using var fixture = new Fixture { Deployed = Fixture.B };
        var conductor = WithTimeoutThen(fixture, new(0, fixture.DiagnosticInventory, Elapsed: TimeSpan.FromSeconds(41.25)));

        await Run(conductor);
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await Run(conductor);

        Assert.Equal(new[] { "read", "tool-list", "tool-list", "tool-list" }, fixture.Calls);
        Assert.Equal("EXECUTOR_TOOLS_DEPLOY executor=one outcome=deployed detail=\"diagnostic-list=timed-out-then-ok elapsed_ms=41250\" diagnostic_tools=none",
            Assert.Single(fixture.Events()));
    }

    private static ConductorExecutorToolsDeploy WithTimeoutThen(Fixture fixture, GoalAcceptanceVerifier.CommandResult retry)
    {
        var attempts = 0;
        return fixture.Create((args, directory, bound, stop) =>
        {
            if (Fixture.DiagnosticScript(args)?.Contains("dotnet tool list --global;", StringComparison.Ordinal) != true || attempts >= 2)
                return fixture.Transport(args, directory, bound, stop);

            fixture.Calls.Add("tool-list");
            return Task.FromResult(++attempts == 1
                ? new GoalAcceptanceVerifier.CommandResult(0, "", TimedOut: true, Elapsed: TimeSpan.FromSeconds(30), Stderr: "first")
                : retry);
        });
    }

    private static ConductorExecutorToolsDeploy WithRepairs(Fixture fixture, List<string> repairs,
        Func<string, GoalAcceptanceVerifier.CommandResult> repair) => fixture.Create((args, directory, bound, stop) =>
    {
        var command = Fixture.DiagnosticScript(args);
        if (command is null || command.Contains("dotnet tool list --global;", StringComparison.Ordinal))
            return fixture.Transport(args, directory, bound, stop);

        repairs.Add(command);
        fixture.Calls.Add("tool-repair");
        return Task.FromResult(repair(command));
    });
}

using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class RemoteExecutorDiagnosticToolsTests
{
    private const string Header = "Package Id  Version  Commands\n------------------------------\n";
    private static readonly RemoteLaneExecutorEntry Entry = new("one", 60, "ssh", "runner", "admin", RunRoot: "D:/runner");

    [Fact]
    public void MissingStackInstallsOnlyTheExactPin()
    {
        var fixture = new Fixture(new(0, Header + "dotnet-dump 9.0.661903 dotnet-dump\n"));

        var report = fixture.Reconcile();

        fixture.AssertCommands("dotnet tool install --global dotnet-stack --version 10.0.750501");
        Assert.Null(report.ListFailure);
        Assert.Collection(report.Results,
            tool => Assert.Equal(new ExecutorDiagnosticToolResult(ExecutorDiagnosticToolPins.Stack, ExecutorDiagnosticToolStatus.Installed), tool),
            tool => Assert.Equal(new ExecutorDiagnosticToolResult(ExecutorDiagnosticToolPins.Dump, ExecutorDiagnosticToolStatus.Matching), tool));
    }

    [Fact]
    public void MatchingInventoryListsOnceAndLeavesBothToolsAlone()
    {
        var fixture = new Fixture(new(0, "\n.NET startup message\n  Package   Id\tVersion   Commands  \r\n" +
            "------------------------------\r\n  DOTNET-STACK  10.0.750501  dotnet-stack\r\n" +
            "dotnet-dump\t9.0.661903   dotnet-dump\r\nother-tool 1.0.0 other-tool\r\n"));

        var report = fixture.Reconcile();

        fixture.AssertCommands();
        Assert.Null(report.ListFailure);
        Assert.Equal(ExecutorDiagnosticToolPins.All.ToArray(), report.Results.Select(tool => tool.Pin).ToArray());
        Assert.All(report.Results, tool => Assert.Equal(ExecutorDiagnosticToolStatus.Matching, tool.Status));
    }

    [Theory]
    [InlineData("8.0.1")]
    [InlineData("9.0.661903-preview.1")]
    [InlineData("10.0.0")]
    public void MismatchedDumpUpdatesInEitherDirection(string installed)
    {
        var fixture = new Fixture(new(0, Header + $"dotnet-stack 10.0.750501 dotnet-stack\ndotnet-dump {installed} dotnet-dump\n"));

        var report = fixture.Reconcile();

        fixture.AssertCommands("dotnet tool update --global dotnet-dump --version 9.0.661903 --allow-downgrade");
        Assert.Null(report.ListFailure);
        Assert.Collection(report.Results,
            tool => Assert.Equal(new ExecutorDiagnosticToolResult(ExecutorDiagnosticToolPins.Stack, ExecutorDiagnosticToolStatus.Matching), tool),
            tool => Assert.Equal(new ExecutorDiagnosticToolResult(ExecutorDiagnosticToolPins.Dump, ExecutorDiagnosticToolStatus.Updated), tool));
    }

    [Fact]
    public void EmptyInventoryInstallsSharedPinsInOrder()
    {
        var fixture = new Fixture(new(0, Header));

        var report = fixture.Reconcile();

        fixture.AssertCommands(ExecutorDiagnosticToolPins.All.Select(pin =>
            $"dotnet tool install --global {pin.PackageId} --version {pin.Version}").ToArray());
        Assert.Equal(ExecutorDiagnosticToolPins.All.ToArray(), report.Results.Select(tool => tool.Pin).ToArray());
        Assert.All(report.Results, tool => Assert.Equal(ExecutorDiagnosticToolStatus.Installed, tool.Status));
    }

    [Fact]
    public void DumpCaptureAndBothResolversUseTheSharedPins()
    {
        var root = VerifiedRepositoryRoot.Find();
        var resolver = File.ReadAllText(Path.Combine(root, "src", "Mcg.AgentOrchestrator.Infrastructure", "Diagnostics", "DotnetDiagnosticTool.cs"));
        var capture = File.ReadAllText(Path.Combine(root, "src", "Mcg.AgentOrchestrator.App", "Orchestration", "ConductorDiagnosticDumpCapture.cs"));

        Assert.Equal(ExecutorDiagnosticToolPins.Dump.PackageId, ExecutorDiagnosticToolPins.Dump.ExecutableName);
        Assert.Equal(ExecutorDiagnosticToolPins.Stack.PackageId, ExecutorDiagnosticToolPins.Stack.ExecutableName);
        Assert.Contains("ResolveDump() => Resolve(ExecutorDiagnosticToolPins.Dump.ExecutableName,", resolver);
        Assert.Contains("ResolveStack() => Resolve(ExecutorDiagnosticToolPins.Stack.ExecutableName,", resolver);
        Assert.Contains("resolveTool is null ? DotnetDiagnosticTool.ResolveDump() : resolveTool()", capture);
    }

    [Theory]
    [InlineData(255, false, Header, "remote-exit-255")]
    [InlineData(0, true, Header, "timed-out")]
    [InlineData(0, false, "unexpected output", "inventory-unparsable")]
    [InlineData(0, false, Header + "dotnet-stack invalid dotnet-stack\n", "inventory-unparsable")]
    [InlineData(0, false, Header + "dotnet-stack 10.0.750501 dotnet-stack\nDOTNET-STACK 8.0.1 dotnet-stack\n", "inventory-unparsable")]
    public void UnusableInventoryNeverTriggersRepair(int exitCode, bool timedOut, string output, string reason)
    {
        var fixture = new Fixture(new(exitCode, output, timedOut));

        var report = fixture.Reconcile();

        fixture.AssertCommands(timedOut ? ["dotnet tool list --global"] : []);
        Assert.Equal(reason, report.ListFailure);
        Assert.Equal(2, report.Results.Count);
        Assert.All(report.Results, tool => Assert.Equal(ExecutorDiagnosticToolStatus.Unverified, tool.Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingCliIsAttributedToTheFirstPinWithoutInstalling(bool suppressed)
    {
        var fixture = new Fixture(new(1, "diagnostic-dotnet-unavailable\r\n"));

        var report = fixture.Reconcile(_ => suppressed);

        fixture.AssertCommands();
        Assert.Null(report.ListFailure);
        Assert.Collection(report.Results,
            tool =>
            {
                Assert.Equal(ExecutorDiagnosticToolPins.Stack, tool.Pin);
                Assert.Equal(suppressed ? ExecutorDiagnosticToolStatus.Deferred : ExecutorDiagnosticToolStatus.Failed, tool.Status);
            },
            tool =>
            {
                Assert.Equal(ExecutorDiagnosticToolPins.Dump, tool.Pin);
                Assert.Equal(ExecutorDiagnosticToolStatus.Unverified, tool.Status);
            });
    }

    [Fact]
    public void TimedOutListRetriesOnceWithMutationBoundAndUsesSecondInventory()
    {
        var fixture = new Fixture(new(0, "", TimedOut: true),
            new(0, Header + "dotnet-stack 10.0.750501 dotnet-stack\ndotnet-dump 9.0.661903 dotnet-dump\n",
                Elapsed: TimeSpan.FromMilliseconds(41250.9)));

        var report = fixture.Reconcile();

        fixture.AssertCommands("dotnet tool list --global");
        Assert.Null(report.ListFailure);
        Assert.Null(report.ListEvidence);
        Assert.Equal(41250L, report.RecoveredElapsedMs);
        Assert.Equal(ExecutorDiagnosticToolPins.All.ToArray(), report.Results.Select(tool => tool.Pin).ToArray());
        Assert.All(report.Results, tool => Assert.Equal(ExecutorDiagnosticToolStatus.Matching, tool.Status));
    }

    [Fact]
    public void TimedOutTwiceReportsRetryFailureWithoutRepair()
    {
        var fixture = new Fixture(new(0, "", TimedOut: true),
            new(255, "", TimedOut: true, Elapsed: TimeSpan.FromMinutes(2), Stderr: "\r\n stalled \rmore", ChildProcessId: 42));

        var report = fixture.Reconcile();

        fixture.AssertCommands("dotnet tool list --global");
        Assert.Equal("timed-out", report.ListFailure);
        Assert.Equal(new DiagnosticListEvidence(120000, true, 255, " stalled "), report.ListEvidence);
        Assert.Null(report.RecoveredElapsedMs);
        Assert.Equal(ExecutorDiagnosticToolPins.All.Length, report.Results.Count);
        Assert.All(report.Results, tool => Assert.Equal(ExecutorDiagnosticToolStatus.Unverified, tool.Status));
    }

    [Theory]
    [InlineData(true, "timed-out")]
    [InlineData(false, "transport-error")]
    public void TransportExceptionsMeasureOnlyTheFinalAttempt(bool timeout, string reason)
    {
        var clock = new ManualRemoteLaneClock();
        var calls = 0;
        var helper = new RemoteExecutorDiagnosticTools((_, _, _, _) =>
        {
            calls++;
            clock.Advance(TimeSpan.FromMilliseconds(calls * 17));
            if (timeout) throw new TimeoutException();
            throw new IOException();
        }, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), clock);

        var report = helper.Reconcile(Entry, "fixture", _ => false);

        Assert.Equal(timeout ? 2 : 1, calls);
        Assert.Equal(reason, report.ListFailure);
        Assert.Equal(new DiagnosticListEvidence(timeout ? 34 : 17, false, null, ""), report.ListEvidence);
    }

    private sealed class Fixture(GoalAcceptanceVerifier.CommandResult listing, GoalAcceptanceVerifier.CommandResult? retry = null)
    {
        private readonly List<(string[] Args, string Directory, TimeSpan Bound, CancellationToken Stop)> _calls = [];

        internal ExecutorDiagnosticToolsReport Reconcile(Func<ExecutorDiagnosticToolPin, bool>? suppress = null)
        {
            var helper = new RemoteExecutorDiagnosticTools((args, directory, bound, stop) =>
            {
                _calls.Add((args, directory, bound, stop));
                var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(args[^1]));
                if (script.Contains("dotnet tool list --global;", StringComparison.Ordinal))
                    return Task.FromResult(_calls.Count == 1 ? listing : retry ?? listing);
                return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, ""));
            }, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeProvider.System);
            return helper.Reconcile(Entry, "fixture", suppress ?? (_ => false));
        }

        internal void AssertCommands(params string[] repairs)
        {
            string[] commands = ["dotnet tool list --global", .. repairs];
            Assert.Equal(commands.Length, _calls.Count);
            for (var index = 0; index < commands.Length; index++)
            {
                var (args, directory, bound, stop) = _calls[index];
                Assert.Equal(new[] { SshRemoteLaneExecutor.SshPath, "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "admin",
                    "powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand" }, args[..^1]);
                Assert.Equal($"try {{ {commands[index]}; exit $LASTEXITCODE }} " +
                    "catch [System.Management.Automation.CommandNotFoundException] { Write-Output diagnostic-dotnet-unavailable; exit 1 }",
                    System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(args[^1])));
                Assert.Equal("fixture", directory);
                Assert.Equal(index == 0 ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(2), bound);
                Assert.Equal(CancellationToken.None, stop);
            }
        }
    }
}

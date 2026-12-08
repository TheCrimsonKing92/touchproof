// Parallel-safe: each test owns its temporary directory and policy reader.
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core.Conductor;

public sealed class OwnerConsoleBoardFillModeCacheTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public void PolicyReader_ReusesUnchangedPolicyAndRetriesInvalidPolicy()
    {
        var path = Path.Combine(_directory, "conductor-policy.json");
        var loads = 0;
        var read = OwnerConsoleFullScreenHost.PolicyReader(new DirectoryInfo(_directory), directory =>
        {
            loads++;
            return ConductorAutonomyPolicy.LoadFromOrchestratorDirectory(directory);
        });

        Assert.Equal(ConductorAutonomyPolicy.Conservative.BoardFillMode, read().BoardFillMode);
        Assert.True(read().Features.Author);
        Assert.Equal(1, loads);

        WritePolicy(ConductorBoardFillMode.Off);
        Assert.Equal(ConductorBoardFillMode.Off, read().BoardFillMode);
        Assert.False(read().Features.Author);
        Assert.Equal(2, loads);

        WritePolicy(ConductorBoardFillMode.File);
        Assert.Equal(ConductorBoardFillMode.File, read().BoardFillMode);
        Assert.True(read().Features.Author);
        Assert.Equal(3, loads);

        File.WriteAllText(path, "invalid JSON");
        Assert.Throws<FormatException>(() => read());
        Assert.Throws<FormatException>(() => read());
        Assert.Equal(5, loads);

        void WritePolicy(ConductorBoardFillMode mode) => File.WriteAllText(path,
            (ConductorAutonomyPolicy.Permissive with
            {
                BoardFillMode = mode,
                Features = ConductorAutonomyPolicy.Permissive.Features with { Author = mode != ConductorBoardFillMode.Off }
            }).ToJson());
    }

    [Fact]
    public void AuthorOwnershipUsesTheSamePolicyObservationAsBoardFill()
    {
        var loads = 0;
        var current = ConductorAutonomyPolicy.Permissive;
        var policy = new OwnerConsoleRefreshPolicy(() => { loads++; return current; }, new(new OwnerConsoleTestClock()));

        Assert.Equal(current.BoardFillMode, policy.Observe());
        Assert.True(policy.IsAuthorEnabled());
        current = current with { BoardFillMode = ConductorBoardFillMode.Off, Features = current.Features with { Author = false } };
        Assert.True(policy.IsAuthorEnabled());
        Assert.Equal(1, loads);

        Assert.Equal(ConductorBoardFillMode.Off, policy.Observe());
        Assert.False(policy.IsAuthorEnabled());
        Assert.False(policy.IsAuthorEnabled());
        Assert.Equal(2, loads);
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}

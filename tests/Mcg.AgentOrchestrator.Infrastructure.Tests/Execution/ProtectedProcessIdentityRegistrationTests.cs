using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class ProtectedProcessIdentityRegistrationTests
{
    [Fact]
    public void ReusedPidDoesNotRefuseRegistration()
    {
        var identity = new ProtectedProcessIdentity(4001, 100);
        long? LiveStart(int pid) => pid == 4001 ? 100 : null;
        bool Ancestry(int _, out WorkerProcessJobs.ProcessAncestryFacts facts)
        { facts = default; return false; }

        Assert.False(WorkerProcessJobs.IsProtectedRegistrationBoundary(4001, 200, identity, LiveStart, Ancestry));
    }

    [Fact]
    public void MatchingLiveIdentityRefusesRegistration()
    {
        var identity = new ProtectedProcessIdentity(4001, 100);
        long? LiveStart(int pid) => pid == 4001 ? 100 : null;
        bool Ancestry(int _, out WorkerProcessJobs.ProcessAncestryFacts facts)
        { facts = default; return false; }

        Assert.True(WorkerProcessJobs.IsProtectedRegistrationBoundary(4001, 100, identity, LiveStart, Ancestry));
    }

    [Fact]
    public void LaterBornCandidateSkipsAncestryLookup()
    {
        var identity = new ProtectedProcessIdentity(4001, 100);
        var ancestryCalls = 0;
        bool Ancestry(int _, out WorkerProcessJobs.ProcessAncestryFacts facts)
        {
            ancestryCalls++;
            facts = default;
            return false;
        }

        Assert.False(WorkerProcessJobs.IsProtectedRegistrationBoundary(5001, 101, identity,
            _ => 100, Ancestry));
        Assert.Equal(0, ancestryCalls);
    }

    [Theory]
    [InlineData(100L)]
    [InlineData(50L)]
    [InlineData(null)]
    public void CandidateWithEqualEarlierOrUnknownStartChecksAncestry(long? startTicks)
    {
        var identity = new ProtectedProcessIdentity(4001, 100);
        var ancestryCalls = 0;
        bool Ancestry(int pid, out WorkerProcessJobs.ProcessAncestryFacts facts)
        {
            Assert.Equal(identity.ProcessId, pid);
            ancestryCalls++;
            facts = default;
            return false;
        }

        Assert.False(WorkerProcessJobs.IsProtectedRegistrationBoundary(5001, startTicks, identity,
            _ => 100, Ancestry));
        Assert.Equal(1, ancestryCalls);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, 200L)]
    public void MissingExitedOrReusedProtectedIdentitySkipsAncestryLookup(bool hasIdentity, long? liveStartTicks)
    {
        ProtectedProcessIdentity? identity = hasIdentity ? new ProtectedProcessIdentity(4001, 100) : null;
        var ancestryCalls = 0;
        bool Ancestry(int _, out WorkerProcessJobs.ProcessAncestryFacts facts)
        {
            ancestryCalls++;
            facts = default;
            return false;
        }

        Assert.False(WorkerProcessJobs.IsProtectedRegistrationBoundary(5001, 50, identity,
            _ => liveStartTicks, Ancestry));
        Assert.Equal(0, ancestryCalls);
    }

    [Fact]
    public void LiveAncestorRefusesRegistration()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/d /q /c \"set /p release=\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        };
        startInfo.Environment.Clear();
        startInfo.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        using var child = Process.Start(startInfo);
        Assert.NotNull(child);
        try
        {
            var candidate = Assert.IsType<ProtectedProcessIdentity>(ProtectedProcessIdentity.Current());
            var childStartTicks = Assert.IsType<long>(ProtectedProcessIdentity.ReadLiveStartTicks(child.Id));
            var identity = new ProtectedProcessIdentity(child.Id, childStartTicks);

            Assert.True(WorkerProcessJobs.IsProtectedRegistrationBoundary(candidate.ProcessId,
                candidate.StartTimeUtcTicks, identity, ProtectedProcessIdentity.ReadLiveStartTicks,
                WorkerProcessJobs.ReadProcessAncestryFactsForTests));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            if (!child.WaitForExit(30_000))
            {
                throw new TimeoutException("The held registration test child did not exit after termination.");
            }
        }
    }
}

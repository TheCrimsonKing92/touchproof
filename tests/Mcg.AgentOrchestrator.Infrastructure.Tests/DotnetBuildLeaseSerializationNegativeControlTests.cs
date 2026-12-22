using System.Reflection;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(TestCollections.DotnetBuildSlots)]
[Trait("Isolation", "DotnetBuildSlots")]
public sealed class DotnetBuildLeaseSerializationNegativeControlTests
{
    private static int s_activeProbes;

    [Fact]
    public void FirstProbeHoldsTheOnlyExecutionLease() => AssertIsolatedProbe();

    [Collection(TestCollections.DotnetBuildSlots)]
    [Trait("Isolation", "DotnetBuildSlots")]
    public sealed class DotnetBuildSlotsPeerProbe
    {
        [Fact]
        public void SecondProbeHoldsTheOnlyExecutionLease() => AssertIsolatedProbe();
    }

    [Fact]
    public void LeaseCountDetectsTwoSimultaneouslyHeldLeases()
    {
        AssertCollectionSerializesProbes();
        var firstOwner = DotnetBuildServerRecovery.RegisterExecutionLease();
        try
        {
            Assert.Equal(1, DotnetBuildServerRecovery.HeldExecutionLeaseCountForTests);
            var secondOwner = DotnetBuildServerRecovery.RegisterExecutionLease();
            try
            {
                Assert.Equal(2, DotnetBuildServerRecovery.HeldExecutionLeaseCountForTests);
            }
            finally
            {
                DotnetBuildServerRecovery.ReleaseExecutionLease(secondOwner, attemptPendingRecovery: false);
            }
        }
        finally
        {
            DotnetBuildServerRecovery.ReleaseExecutionLease(firstOwner, attemptPendingRecovery: false);
        }
    }

    [Fact]
    public async Task WorkerThreadsAttributeBothLeasesToTheTestClass()
    {
        var className = typeof(DotnetBuildLeaseSerializationNegativeControlTests).FullName!;
        var events = new List<(string? ClassName, bool Acquired, int Held)>();
        // During the operator capture the fixture already observes these same leases.
        using var observation = DotnetBuildLeaseCensusFixture.ActiveRecorder is null
            ? DotnetBuildLeaseCensusFixture.ObserveLeases((owner, acquired, held) => events.Add((owner, acquired, held)))
            : null;

        var taskOwner = await Task.Run(DotnetBuildServerRecovery.RegisterExecutionLease);
        try
        {
            string? threadOwner = null;
            var thread = new Thread(() => threadOwner = DotnetBuildServerRecovery.RegisterExecutionLease());
            thread.Start();
            thread.Join();
            try
            {
                Assert.Equal(className, taskOwner);
                Assert.Equal(className, threadOwner);
            }
            finally
            {
                Task release;
                using (ExecutionContext.SuppressFlow())
                    release = Task.Run(() => DotnetBuildServerRecovery.ReleaseExecutionLease(threadOwner, attemptPendingRecovery: false));
                await release;
            }
        }
        finally
        {
            DotnetBuildServerRecovery.ReleaseExecutionLease(taskOwner, attemptPendingRecovery: false);
        }

        if (observation is not null)
        {
            Assert.Equal(0, observation.Failures);
            Assert.Equal([(className, true, 1), (className, true, 2), (className, false, 1), (className, false, 0)], events);
        }
    }

    private static void AssertIsolatedProbe()
    {
        AssertCollectionSerializesProbes();
        var activeProbes = Interlocked.Increment(ref s_activeProbes);
        try
        {
            var owner = DotnetBuildServerRecovery.RegisterExecutionLease();
            try
            {
                Assert.Equal(1, activeProbes);
                Assert.Equal(1, DotnetBuildServerRecovery.HeldExecutionLeaseCountForTests);
            }
            finally
            {
                DotnetBuildServerRecovery.ReleaseExecutionLease(owner, attemptPendingRecovery: false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref s_activeProbes);
        }
    }

    private static void AssertCollectionSerializesProbes()
    {
        var definition = typeof(DotnetBuildSlotsCollection).GetCustomAttribute<CollectionDefinitionAttribute>();
        Assert.NotNull(definition);
        Assert.True(definition.DisableParallelization);

        // Both facts must be serialized even on a runner where their bodies happen not to overlap.
        foreach (var type in new[] { typeof(DotnetBuildLeaseSerializationNegativeControlTests), typeof(DotnetBuildSlotsPeerProbe) })
        {
            Assert.Equal(definition.Name, type.GetCustomAttribute<CollectionAttribute>()?.Name);
        }
    }
}

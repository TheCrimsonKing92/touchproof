namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[Collection(TestCollections.JobAccounting)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class ProcessOwnerRegistryTestsExecutionScope
{
    [Fact]
    public async Task InstalledRegistry_FlowsToStartedWork_AndIsInvisibleToUnrelatedWork()
    {
        using var registry = new ProcessOwnerRegistry();
        Assert.True(registry.TryInstall());
        Assert.Same(registry, ProcessOwnerRegistry.Current);
        await Task.Run(() => Assert.Same(registry, ProcessOwnerRegistry.Current));

        Task unrelated;
        using (ExecutionContext.SuppressFlow())
            unrelated = Task.Run(() => Assert.Null(ProcessOwnerRegistry.Current));

        await unrelated;
    }

    [Fact]
    public async Task UnrelatedFlow_CanInstallItsOwnRegistry_WhileAnotherIsInstalled()
    {
        using var first = new ProcessOwnerRegistry();
        using var independent = new ProcessOwnerRegistry();
        Assert.True(first.TryInstall());

        Task unrelated;
        using (ExecutionContext.SuppressFlow())
            unrelated = Task.Run(() =>
            {
                Assert.True(independent.TryInstall());
                Assert.Same(independent, ProcessOwnerRegistry.Current);
            });

        await unrelated;
        Assert.Same(first, ProcessOwnerRegistry.Current);
    }

    [Fact]
    public void DisposedRegistry_IsNoLongerCurrent_AndASecondInstallSucceeds()
    {
        using var first = new ProcessOwnerRegistry();
        using var next = new ProcessOwnerRegistry();
        Assert.True(first.TryInstall());
        Assert.False(next.TryInstall());
        var inherited = Assert.IsType<ExecutionContext>(ExecutionContext.Capture());

        first.Dispose();
        Assert.Null(ProcessOwnerRegistry.Current);

        ExecutionContext.Run(inherited, _ =>
        {
            Assert.Null(ProcessOwnerRegistry.Current);
            Assert.True(next.TryInstall());
            Assert.Same(next, ProcessOwnerRegistry.Current);

            first.Dispose();
            Assert.Same(next, ProcessOwnerRegistry.Current);
        }, null);

        Assert.Null(ProcessOwnerRegistry.Current);
    }
}

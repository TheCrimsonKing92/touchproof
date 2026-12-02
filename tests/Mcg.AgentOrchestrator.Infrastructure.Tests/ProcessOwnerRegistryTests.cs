using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class ProcessOwnerRegistryTests
{
    [Theory]
    [InlineData("Worker")]
    [InlineData("Evidence")]
    [InlineData("Repair")]
    [InlineData("Gate")]
    public void RegistrationOwnsAndClosesTheDuplicate(string name)
    {
        var kind = Enum.Parse<ProcessOwnerKind>(name);
        using var registry = new ProcessOwnerRegistry();
        using var handle = new SafeFileHandle((nint)123, ownsHandle: false);
        var id = registry.Register(kind, handle, dispatchPid: 42);
        var entry = Assert.Single(registry.Snapshot());
        Assert.Equal(id, entry.Id);
        Assert.Equal(kind, entry.Owner);
        Assert.Same(handle, entry.Handle);
        Assert.Equal(42, entry.DispatchPid);

        registry.Drop(id);

        Assert.Empty(registry.Snapshot());
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public void NamedGateIsRegisteredOnceAndSuppliesItsFinalCountersAfterDrop()
    {
        using var registry = new ProcessOwnerRegistry();
        registry.RegisterNamed(ProcessOwnerKind.Gate, "named-gate", existing: false);
        registry.RegisterNamed(ProcessOwnerKind.Gate, "named-gate", existing: true);
        var entry = Assert.Single(registry.Snapshot());
        Assert.Equal(ProcessOwnerKind.Gate, entry.Owner);
        Assert.Equal("named-gate", entry.JobName);
        Assert.False(entry.Existing);
        Assert.Null(entry.Handle);

        var final = new ProcessOwnerJobCounters(5000, 8, 6, 4, 0);
        registry.CompleteNamed("named-gate", final);

        Assert.Empty(registry.Snapshot());
        var completed = new List<ProcessOwnerRegistration>();
        registry.Observe(completed.Add);
        Assert.Equal(final, Assert.Single(completed).Final);
        completed.Clear();
        registry.Observe(completed.Add);
        Assert.Empty(completed);
    }
}

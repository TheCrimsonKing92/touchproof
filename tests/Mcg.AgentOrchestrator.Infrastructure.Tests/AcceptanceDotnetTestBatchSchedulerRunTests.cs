using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: every scheduler, cancellation source and event gate belongs to one test.
public sealed class AcceptanceDotnetTestBatchSchedulerRunTests
{
    [Fact]
    public async Task LaterGroupsWaitForTheFirstGroupOrBuild()
    {
        await using var fixture = new RunFixture("a", "b");
        fixture.Start();
        await Observe(fixture.Started[0].Task, "first group started");
        Assert.False(fixture.Build.Task.IsCompleted);
        Assert.False(fixture.Release[0].Task.IsCompleted);
        Assert.False(fixture.Started[1].Task.IsCompleted);
        Assert.Equal(0, fixture.PrebuildReads);

        fixture.Build.SetResult();
        await Observe(fixture.Started[1].Task, "second group after successful build");
        Assert.False(fixture.Release[0].Task.IsCompleted);
        fixture.ReleaseAll();
        Assert.Equal(new[] { "a", "b" }, await fixture.Results());
        Assert.Equal(1, fixture.PrebuildReads);
    }

    [Fact]
    public async Task SuccessfulPrebuildSharesTwoSlotsAndReturnsPartsInGroupOrder()
    {
        await using var fixture = new RunFixture("a", "b", "c", "d");
        var active = 0;
        var entries = new ConcurrentQueue<int>();
        fixture.Build.SetResult();
        fixture.Start(async (check, token) =>
        {
            entries.Enqueue(Interlocked.Increment(ref active));
            var index = fixture.Index(check);
            fixture.Started[index].SetResult();
            try
            {
                await fixture.Release[index].Task.WaitAsync(token);
                return (check, false);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });

        await Observe(fixture.Started[1].Task, "two occupied slots");
        Assert.Equal(2, Volatile.Read(ref active));
        Assert.False(fixture.Started[2].Task.IsCompleted);
        Assert.False(fixture.Started[3].Task.IsCompleted);
        fixture.Release[1].SetResult();
        await Observe(fixture.Started[2].Task, "third group after slot release");
        fixture.Release[2].SetResult();
        await Observe(fixture.Started[3].Task, "fourth group after slot release");
        fixture.Release[3].SetResult();
        fixture.Release[0].SetResult();

        Assert.Equal(new[] { "a", "b", "c", "d" }, await fixture.Results());
        Assert.Equal(4, entries.Count);
        Assert.All(entries, count => Assert.InRange(count, 1, 2));
        Assert.Equal(0, Volatile.Read(ref active));
        Assert.Equal(1, fixture.PrebuildReads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOrAbsentPrebuildRunsSeriallyAndStopsBeforeLaterGroups(bool buildCompleted)
    {
        await using var fixture = new RunFixture("a", "b", "c", "d");
        var order = new ConcurrentQueue<string>();
        var active = 0;
        var entries = new ConcurrentQueue<int>();
        fixture.PrebuildPassed = false;
        if (buildCompleted)
            fixture.Build.SetResult();
        fixture.Start(async (check, token) =>
        {
            order.Enqueue(check);
            entries.Enqueue(Interlocked.Increment(ref active));
            var index = fixture.Index(check);
            fixture.Started[index].SetResult();
            try
            {
                await fixture.Release[index].Task.WaitAsync(token);
                return (check, check == "c");
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });

        await Observe(fixture.Started[0].Task, "first serial group");
        Assert.False(fixture.Started[1].Task.IsCompleted);
        fixture.Release[0].SetResult();
        await Observe(fixture.Started[1].Task, "second serial group");
        Assert.False(fixture.Started[2].Task.IsCompleted);
        fixture.Release[1].SetResult();
        await Observe(fixture.Started[2].Task, "third serial group");
        Assert.False(fixture.Started[3].Task.IsCompleted);
        fixture.Release[2].SetResult();

        Assert.Equal(new[] { "a", "b", "c" }, await fixture.Results());
        Assert.Equal(new[] { "a", "b", "c" }, order.ToArray());
        Assert.All(entries, count => Assert.Equal(1, count));
        Assert.False(fixture.Started[3].Task.IsCompleted);
        Assert.Equal(1, fixture.PrebuildReads);
    }

    [Fact]
    public async Task PartitionGroupReceivesTheFullSlotBudgetWithoutTakingASlot()
    {
        await using var fixture = new RunFixture("p1", "p2", "a");
        var partitionStarted = Gate();
        var availableSlots = -1;
        fixture.Start(partition: async (group, slots, token) =>
        {
            Assert.Equal(new[] { "p1", "p2" }, group.Checks);
            availableSlots = slots.CurrentCount;
            partitionStarted.SetResult();
            await fixture.Release[0].Task.WaitAsync(token);
            return "partitions";
        });

        await Observe(partitionStarted.Task, "partition group entry");
        Assert.Equal(2, availableSlots);
        Assert.False(fixture.Started[2].Task.IsCompleted);
        fixture.Build.SetResult();
        await Observe(fixture.Started[2].Task, "single group beside partition group");
        fixture.ReleaseAll();
        Assert.Equal(new[] { "partitions", "a" }, await fixture.Results());
    }

    [Fact]
    public async Task KeyedSingleCheckStartsBeforeThePartitionGroupFinishes()
    {
        string[] checks = ["p1", "p2", "k"];
        static IReadOnlyCollection<string> Keys(string check) => check == "k" ? ["host:X"] : [];
        Assert.True(AcceptanceDotnetTestBatchScheduler.CanOverlap(checks, true, 2,
            _ => true, check => check.StartsWith('p'), Keys));

        await using var fixture = new RunFixture(checks);
        var events = new ConcurrentQueue<string>();
        var partitionStarted = Gate();
        var singleFinished = Gate();
        fixture.Start(
            single: async (check, token) =>
            {
                events.Enqueue("k-start");
                var index = fixture.Index(check);
                fixture.Started[index].SetResult();
                await fixture.Release[index].Task.WaitAsync(token);
                events.Enqueue("k-finish");
                singleFinished.SetResult();
                return (check, false);
            },
            partition: async (_, _, token) =>
            {
                events.Enqueue("partition-start");
                partitionStarted.SetResult();
                await fixture.Release[0].Task.WaitAsync(token);
                events.Enqueue("partition-finish");
                return "partitions";
            },
            keys: Keys);

        await Observe(partitionStarted.Task, "partition group entry");
        fixture.Build.SetResult();
        await Observe(fixture.Started[2].Task, "keyed check entry with the partition group held");
        fixture.Release[2].SetResult();
        await Observe(singleFinished.Task, "keyed check finish with the partition group held");
        fixture.Release[0].SetResult();

        Assert.Equal(new[] { "partitions", "k" }, await fixture.Results());
        Assert.Equal(new[] { "partition-start", "k-start", "k-finish", "partition-finish" }, events.ToArray());
    }

    [Fact]
    public async Task SharedKeySingleChecksRunOneAtATimeWhileADifferentKeyOverlapsThePartitionGroup()
    {
        await using var fixture = new RunFixture("p1", "p2", "k1", "k2", "m");
        SemaphoreSlim? sharedSlots = null;
        var partitionFinished = Gate();
        var sharedKeyHolders = 0;
        var sharedKeyEntries = new ConcurrentQueue<int>();
        fixture.Build.SetResult();
        fixture.Start(
            single: async (check, token) =>
            {
                var holdsSharedKey = check is "k1" or "k2";
                if (holdsSharedKey)
                    sharedKeyEntries.Enqueue(Interlocked.Increment(ref sharedKeyHolders));
                var index = fixture.Index(check);
                fixture.Started[index].SetResult();
                try
                {
                    await fixture.Release[index].Task.WaitAsync(token);
                    return (check, false);
                }
                finally
                {
                    if (holdsSharedKey)
                        Interlocked.Decrement(ref sharedKeyHolders);
                }
            },
            partition: async (_, slots, token) =>
            {
                sharedSlots = slots;
                await fixture.Release[0].Task.WaitAsync(token);
                partitionFinished.SetResult();
                return "partitions";
            },
            budget: 3,
            keys: check => check switch
            {
                "k1" => ["host:X", "host:A", " HOST:x "],
                "k2" => ["host:B", " host:x "],
                "m" => ["host:Y"],
                _ => []
            });

        // Prebuild was complete before Start, so every follower has reached its first wait.
        await Observe(fixture.Started[2].Task, "first shared-key check entry");
        await Observe(fixture.Started[4].Task, "different-key check entry");
        Assert.False(partitionFinished.Task.IsCompleted);
        Assert.Equal(1, sharedSlots!.CurrentCount);
        Assert.False(fixture.Started[3].Task.IsCompleted);

        fixture.Release[2].SetResult();
        await Observe(fixture.Started[3].Task, "second shared-key check entry after the first releases");
        Assert.False(partitionFinished.Task.IsCompleted);
        fixture.ReleaseAll();

        Assert.Equal(new[] { "partitions", "k1", "k2", "m" }, await fixture.Results());
        Assert.Equal(new[] { 1, 1 }, sharedKeyEntries.ToArray());
    }

    [Fact]
    public async Task StopBatchDropsAGroupWaitingForASlotAndDrainsStartedGroups()
    {
        await using var fixture = new RunFixture("a", "b", "c");
        var stopObserved = Gate();
        fixture.Build.SetResult();
        fixture.Start(async (check, token) =>
        {
            var index = fixture.Index(check);
            fixture.Started[index].SetResult();
            using var registration = token.Register(() => stopObserved.TrySetResult());
            // The first started group deliberately finishes only when its event is released.
            await fixture.Release[index].Task;
            return (check, check == "b");
        });

        await Observe(fixture.Started[1].Task, "two groups holding both slots");
        Assert.False(fixture.Started[2].Task.IsCompleted);
        fixture.Release[1].SetResult();
        await Observe(stopObserved.Task, "batch stop requested");
        Assert.False(fixture.Run!.IsCompleted);
        fixture.Release[0].SetResult();
        Assert.Equal(new[] { "a", "b" }, await fixture.Results());
        Assert.False(fixture.Started[2].Task.IsCompleted);
    }

    [Fact]
    public async Task DelegateFailureRethrowsTheSameExceptionAfterEveryStartedGroupFinishes()
    {
        await using var fixture = new RunFixture("a", "b", "c");
        var failure = new InvalidOperationException("delegate failure");
        var stopObserved = Gate();
        var secondFinished = Gate();
        var finished = new ConcurrentQueue<int>();
        fixture.Build.SetResult();
        fixture.Start(async (check, token) =>
        {
            var index = fixture.Index(check);
            fixture.Started[index].SetResult();
            using var registration = token.Register(() => stopObserved.TrySetResult());
            try
            {
                await fixture.Release[index].Task;
                if (check == "a")
                    throw failure;
                if (check == "b")
                    secondFinished.SetResult();
                return (check, false);
            }
            finally
            {
                finished.Enqueue(index);
            }
        });

        await Observe(fixture.Started[1].Task, "second group before delegate failure");
        fixture.Release[0].SetResult();
        await Observe(stopObserved.Task, "failure requested stop");
        Assert.False(fixture.Run!.IsCompleted);
        Assert.False(secondFinished.Task.IsCompleted);
        // A failed delegate releases its slot before the exception handler requests stop,
        // so another group may already have entered. Drain every group that started.
        fixture.ReleaseAll();
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Results());
        Assert.Same(failure, thrown);
        Assert.True(secondFinished.Task.IsCompleted);
        Assert.Equal(Enumerable.Range(0, fixture.Started.Length)
            .Where(index => fixture.Started[index].Task.IsCompleted), finished.Order());
    }

    [Fact]
    public async Task InvalidationBeforeAGroupStartsContributesNoPart()
    {
        await using var fixture = new RunFixture("a", "b", "c");
        var invalidated = 0;
        fixture.Start(invalidated: () => Volatile.Read(ref invalidated) != 0);
        await Observe(fixture.Started[0].Task, "first group before invalidation");
        Volatile.Write(ref invalidated, 1);
        fixture.Build.SetResult();
        fixture.Release[0].SetResult();
        Assert.Equal(new[] { "a" }, await fixture.Results());
        Assert.False(fixture.Started[1].Task.IsCompleted);
        Assert.False(fixture.Started[2].Task.IsCompleted);
    }

    [Fact]
    public async Task InvalidationWhileWaitingForASlotIsRecheckedAfterAcquiringIt()
    {
        await using var fixture = new RunFixture("a", "b", "c");
        var invalidated = 0;
        fixture.Build.SetResult();
        fixture.Start(invalidated: () => Volatile.Read(ref invalidated) != 0);
        await Observe(fixture.Started[1].Task, "two occupied slots before invalidation");
        Assert.False(fixture.Started[2].Task.IsCompleted);
        Volatile.Write(ref invalidated, 1);
        fixture.ReleaseAll();
        Assert.Equal(new[] { "a", "b" }, await fixture.Results());
        Assert.False(fixture.Started[2].Task.IsCompleted);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task CallerCancellationIsRethrownAfterDraining(bool waitForKey, int budget)
    {
        await using var fixture = new RunFixture("a", "b", "c");
        var finished = new ConcurrentQueue<string>();
        fixture.Build.SetResult();
        fixture.Start(async (check, token) =>
        {
            var index = fixture.Index(check);
            fixture.Started[index].SetResult();
            try
            {
                await fixture.Release[index].Task.WaitAsync(token);
                return (check, false);
            }
            finally
            {
                finished.Enqueue(check);
            }
        }, budget: budget, keys: check => (waitForKey, check) switch
        {
            (true, "a") => ["host:X"],
            (true, "c") => ["host:A", "host:X"],
            _ => []
        });

        await Observe(fixture.Started[1].Task, "started groups before caller cancellation");
        Assert.False(fixture.Started[2].Task.IsCompleted);
        fixture.Cancellation.Cancel();
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Results());
        Assert.Equal(fixture.Cancellation.Token, thrown.CancellationToken);
        Assert.Equal(new[] { "a", "b" }, finished.Order().ToArray());
        Assert.False(fixture.Started[2].Task.IsCompleted);
    }

    [Fact]
    public async Task UnkeyedSingleCheckStartsBesideThePartitionGroupWhileASharedKeyCheckWaits()
    {
        string[] checks = ["p1", "p2", "c", "a"];
        Assert.True(AcceptanceDotnetTestBatchScheduler.CanOverlap<string>(
            checks, true, 2, _ => true, check => check.StartsWith('p'), BatchKeys));

        await using var fixture = new RunFixture(checks);
        fixture.Start(partition: async (group, _, token) =>
        {
            fixture.Started[group.Index].SetResult();
            await fixture.Release[group.Index].Task.WaitAsync(token);
            return "partitions";
        }, keys: BatchKeys);
        await Observe(fixture.Started[0].Task, "partition entry");
        fixture.Build.SetResult();
        await Observe(fixture.Started[3].Task, "unkeyed check beside the held partition");
        Assert.False(fixture.Started[2].Task.IsCompleted);
        fixture.ReleaseAll();
        Assert.Equal(new[] { "partitions", "c", "a" }, await fixture.Results());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedKeySingleCheckAndPartitionGroupNeverRunTogetherInEitherStartOrder(bool partitionFirst)
    {
        string[] checks = partitionFirst ? ["p1", "p2", "c", "a"] : ["c", "p1", "p2", "a"];
        await using var fixture = new RunFixture(checks);
        var follower = partitionFirst ? fixture.Index("c") : fixture.Index("p1");
        var events = new ConcurrentQueue<string>();
        async Task Hold(int index, CancellationToken token)
        {
            events.Enqueue(checks[index] + "-start");
            fixture.Started[index].SetResult();
            await fixture.Release[index].Task.WaitAsync(token);
            events.Enqueue(checks[index] + "-finish");
        }

        fixture.Start(
            partition: async (group, _, token) =>
            {
                await Hold(group.Index, token);
                return "partitions";
            },
            single: async (check, token) =>
            {
                if (check == "a")
                    fixture.Started[fixture.Index(check)].SetResult();
                else
                    await Hold(fixture.Index(check), token);
                return (check, false);
            },
            keys: BatchKeys);
        await Observe(fixture.Started[0].Task, "first key holder");
        fixture.Build.SetResult();
        // The scheduler has attempted the conflicting follower before reaching a.
        await Observe(fixture.Started[3].Task, "unrelated follower entry");
        Assert.False(fixture.Started[follower].Task.IsCompleted);
        fixture.Release[0].SetResult();
        await Observe(fixture.Started[follower].Task, "conflicting follower after key release");
        fixture.ReleaseAll();
        string[] expected = partitionFirst ? ["partitions", "c", "a"] : ["c", "partitions", "a"];
        Assert.Equal(expected, await fixture.Results());
        Assert.Equal(new[] { checks[0] + "-start", checks[0] + "-finish",
            checks[follower] + "-start", checks[follower] + "-finish" }, events);
    }

    private static IReadOnlyCollection<string> BatchKeys(string check) => check switch
    {
        "p1" => ["host:H"],
        "p2" => ["xunit:S"],
        "c" => ["host:B", " XUNIT:s "],
        _ => []
    };

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Observe(Task task, string expectedEvent)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Hang guard: did not observe {expectedEvent}.");
        }
    }

    private sealed class RunFixture(params string[] checks) : IAsyncDisposable
    {
        internal readonly TaskCompletionSource Build = Gate();
        internal readonly TaskCompletionSource[] Started = checks.Select(_ => Gate()).ToArray();
        internal readonly TaskCompletionSource[] Release = checks.Select(_ => Gate()).ToArray();
        internal readonly CancellationTokenSource Cancellation = new();
        internal bool PrebuildPassed = true;
        internal int PrebuildReads;
        internal Task<IReadOnlyList<string>>? Run;

        internal int Index(string check) => Array.IndexOf(checks, check);

        internal void Start(
            Func<string, CancellationToken, Task<(string Part, bool StopBatch)>>? single = null,
            Func<AcceptanceDotnetTestBatchGroup<string>, SemaphoreSlim, CancellationToken, Task<string>>? partition = null,
            Func<bool>? invalidated = null,
            int budget = 2,
            Func<string, IReadOnlyCollection<string>>? keys = null)
        {
            Run = AcceptanceDotnetTestBatchScheduler.RunAsync(
                AcceptanceDotnetTestBatchScheduler.Group(checks, check => check.StartsWith('p')),
                budget, Build.Task,
                () => { Interlocked.Increment(ref PrebuildReads); return PrebuildPassed; },
                invalidated ?? (() => false),
                partition ?? ((_, _, _) => throw new InvalidOperationException("Unexpected partition group.")),
                single ?? RunSingle, Cancellation.Token, exclusiveResourceKeys: keys);
        }

        private async Task<(string Part, bool StopBatch)> RunSingle(string check, CancellationToken token)
        {
            var index = Index(check);
            Started[index].SetResult();
            await Release[index].Task.WaitAsync(token);
            return (check, false);
        }

        internal async Task<IReadOnlyList<string>> Results()
        {
            await Observe(Run!, "batch completion after draining");
            return await Run!;
        }

        internal void ReleaseAll()
        {
            foreach (var gate in Release)
                gate.TrySetResult();
        }

        public async ValueTask DisposeAsync()
        {
            Cancellation.Cancel();
            Build.TrySetResult();
            ReleaseAll();
            try
            {
                if (Run is not null)
                    await Observe(Run, "fixture cleanup draining started groups");
            }
            catch (Exception) when (Run?.IsCompleted == true)
            {
                // Outcome assertions belong to the test; cleanup drains faults as well as successes.
            }
            finally
            {
                Cancellation.Dispose();
            }
        }
    }
}

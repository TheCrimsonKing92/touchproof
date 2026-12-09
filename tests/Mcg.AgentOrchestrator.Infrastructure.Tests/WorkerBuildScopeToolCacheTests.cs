using System.Text.RegularExpressions;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

[Xunit.Collection("IsolatedProcessSpawningRemainderC")]
[Xunit.Trait("Isolation", "ProcessSpawning")]
public sealed class WorkerBuildScopeToolCacheTests
{
    private readonly Xunit.ITestOutputHelper _output;
    public WorkerBuildScopeToolCacheTests(Xunit.ITestOutputHelper output) => _output = output;

    [Xunit.Fact]
    public void RepeatedHelper_CorruptEntryAndConcurrentMisses_ReuseValidOutput()
    {
        using var fixture = new WorkerBuildScopeToolCacheFixture();
        var work = fixture.Work("work");
        var logBase = Path.Combine(fixture.Parent, "vectors.txt");
        var runs = fixture.RepeatedHelpers(work, logBase);
        var log = logBase + ".0";
        var first = runs[0];
        Success(first);
        var miss = CacheLine(first.Stdout);
        Assert.Matches(@"^scope-tool: cache=miss digest=[a-f0-9]{12} build_ms=\d+$", miss);
        Assert.Single(BuildVectors(log)); // positive control: this logger sees the bootstrap command
        Assert.Equal(2, ScopeVectors(log).Length); // discovery and the final scope re-check
        var entry = Assert.Single(Directory.GetDirectories(fixture.Cache));
        WorkerBuildScopeToolCacheFixture.ValidEntry(entry);
        Assert.Contains("digest=" + Path.GetFileName(entry)[..12], miss);

        log = logBase + ".1";
        var second = runs[1];
        Success(second);
        Assert.Equal("scope-tool: cache=hit digest=" + Path.GetFileName(entry)[..12], CacheLine(second.Stdout));
        Assert.Empty(BuildVectors(log));
        Assert.Equal(2, ScopeVectors(log).Length);
        Assert.Equal(ScopeLine(first.Stdout), ScopeLine(second.Stdout));
        Assert.True(first.Stdout.IndexOf(miss, StringComparison.Ordinal) < first.Stdout.IndexOf(ScopeLine(first.Stdout), StringComparison.Ordinal));

        log = logBase + ".2";
        var repaired = runs[2];
        Success(repaired);
        Assert.Equal(Digest(miss), Digest(CacheLine(repaired.Stdout)));
        Assert.Contains("cache=miss", CacheLine(repaired.Stdout));
        Assert.Single(BuildVectors(log));
        Assert.Equal(2, ScopeVectors(log).Length);
        WorkerBuildScopeToolCacheFixture.ValidEntry(entry);
        Assert.Single(Directory.GetDirectories(fixture.Cache));
        log = logBase + ".3";
        var afterRepair = runs[3];
        Success(afterRepair);
        Assert.Equal(CacheLine(second.Stdout), CacheLine(afterRepair.Stdout));
        Assert.Empty(BuildVectors(log));

        // Both real helper processes must reach the stubbed bootstrap command
        // before either is allowed to publish. No wall-clock pacing is involved.
        Directory.Delete(entry, recursive: true);
        var name = "Local\\scope-cache-" + Guid.NewGuid().ToString("N");
        using var readyOne = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-one");
        using var readyTwo = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-two");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-release");
        var startOne = fixture.Helper(fixture.Work("one"), "barrier", Path.Combine(fixture.Parent, "one.txt"));
        var startTwo = fixture.Helper(fixture.Work("two"), "barrier", Path.Combine(fixture.Parent, "two.txt"));
        foreach (var start in new[] { startOne, startTwo })
        {
            start.Environment["CACHE_RELEASE"] = name + "-release";
        }
        startOne.Environment["CACHE_READY"] = name + "-one";
        startTwo.Environment["CACHE_READY"] = name + "-two";
        using var captureOne = TestChildProcessCapture.Start(startOne, WorkerBuildScopeToolCacheFixture.Start);
        using var captureTwo = TestChildProcessCapture.Start(startTwo, WorkerBuildScopeToolCacheFixture.Start);
        try
        {
            Assert.True(readyOne.WaitOne(TimeSpan.FromMinutes(5)), "First helper never reached the bootstrap barrier.");
            Assert.True(readyTwo.WaitOne(TimeSpan.FromMinutes(5)), "Second helper never reached the bootstrap barrier.");
        }
        finally { release.Set(); }
        var concurrentOne = captureOne.Complete(TimeSpan.FromMinutes(10));
        var concurrentTwo = captureTwo.Complete(TimeSpan.FromMinutes(10));
        foreach (var result in new[] { concurrentOne, concurrentTwo })
        {
            Success(result);
            Assert.Contains("cache=miss", CacheLine(result.Stdout));
            Assert.Equal(Digest(miss), Digest(CacheLine(result.Stdout)));
        }
        Assert.Single(BuildVectors(Path.Combine(fixture.Parent, "one.txt")));
        Assert.Single(BuildVectors(Path.Combine(fixture.Parent, "two.txt")));
        WorkerBuildScopeToolCacheFixture.ValidEntry(Assert.Single(Directory.GetDirectories(fixture.Cache)));
    }

    [Xunit.Fact]
    public void Helper_StubbedMultiRidBuild_PublishesAndReusesRuntimeClosure()
    {
        using var fixture = new WorkerBuildScopeToolCacheFixture();
        var work = fixture.Work("work");
        var coldLog = Path.Combine(fixture.Parent, "cold.txt");
        var cold = WorkerBuildScopeToolCacheFixture.Run(fixture.Helper(work, "stub", coldLog));
        Success(cold);
        Assert.Contains("cache=miss", CacheLine(cold.Stdout));
        Assert.Single(BuildVectors(coldLog));
        Assert.DoesNotContain("[\"--info\"]", File.ReadAllLines(coldLog));
        var entry = Assert.Single(Directory.GetDirectories(fixture.Cache));
        WorkerBuildScopeToolCacheFixture.ValidEntry(entry);
        AssertClosureEntry(entry);

        var hit = "scope-tool: cache=hit digest=" + Path.GetFileName(entry)[..12];
        var warmLog = Path.Combine(fixture.Parent, "warm.txt");
        var warm = WorkerBuildScopeToolCacheFixture.Run(fixture.Helper(work, "fail", warmLog));
        Success(warm);
        Assert.Equal(hit, CacheLine(warm.Stdout));
        Assert.Empty(BuildVectors(warmLog));
        Assert.Equal(ScopeLine(cold.Stdout), ScopeLine(warm.Stdout));

        // Re-create the full-output entry layout to compare the same scope invocation.
        fixture.RestoreFullBuildOutput(entry);
        Assert.Contains(EntryFiles(entry), file => file.StartsWith("runtimes/linux-", StringComparison.Ordinal));
        Assert.Contains(EntryFiles(entry), file => file.StartsWith("runtimes/osx-", StringComparison.Ordinal));
        var fullLog = Path.Combine(fixture.Parent, "full.txt");
        var full = WorkerBuildScopeToolCacheFixture.Run(fixture.Helper(work, "fail", fullLog));
        Success(full);
        Assert.Equal(hit, CacheLine(full.Stdout));
        Assert.Empty(BuildVectors(fullLog));
        Assert.Equal(ScopeLine(full.Stdout), ScopeLine(cold.Stdout));
    }

    [Xunit.Fact]
    public void FinalScopeRecheck_ConcurrentBudgetSweep_ReusesSameToolAndScope()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows directory-rename sharing semantics.");
        using var fixture = new WorkerBuildScopeToolCacheFixture();
        var work = fixture.Work("work");
        var coldLog = Path.Combine(fixture.Parent, "cold.txt");
        var cold = WorkerBuildScopeToolCacheFixture.Run(fixture.Helper(work, "stub", coldLog));
        Success(cold);
        Assert.Contains("cache=miss", CacheLine(cold.Stdout));
        Assert.Single(BuildVectors(coldLog));
        var entry = Assert.Single(Directory.GetDirectories(fixture.Cache));
        var dll = Path.Combine(entry, "WorkerBuildScopeTool.dll");
        WorkerBuildScopeToolCacheFixture.ValidEntry(entry);
        AssertClosureEntry(entry);

        var warmLog = Path.Combine(fixture.Parent, "warm.txt");
        var warm = WorkerBuildScopeToolCacheFixture.Run(fixture.Helper(work, "stub", warmLog));
        Success(warm);
        var expectedHit = "scope-tool: cache=hit digest=" + Path.GetFileName(entry)[..12];
        Assert.Equal(expectedHit, CacheLine(warm.Stdout));
        Assert.Empty(BuildVectors(warmLog));

        var now = RetentionReclaimFixture.Now;
        Directory.SetLastWriteTimeUtc(entry, now.AddHours(-2).UtcDateTime);
        for (var index = 1; index <= 8; index++)
        {
            var newer = Directory.CreateDirectory(Path.Combine(fixture.Cache, index.ToString("x64")));
            File.WriteAllText(Path.Combine(newer.FullName, "payload.txt"), "newer");
            newer.LastWriteTimeUtc = now.UtcDateTime;
        }

        var eventName = "Local\\scope-cache-final-" + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName + "-ready");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, eventName + "-release");
        var concurrentLog = Path.Combine(fixture.Parent, "concurrent.txt");
        var start = fixture.Helper(work, "stub", concurrentLog);
        start.Environment["CACHE_SCOPE_READY"] = eventName + "-ready";
        start.Environment["CACHE_SCOPE_RELEASE"] = eventName + "-release";
        using var capture = TestChildProcessCapture.Start(start, WorkerBuildScopeToolCacheFixture.Start);
        try
        {
            Assert.True(ready.WaitOne(TimeSpan.FromMinutes(5)), "The helper did not reach the final scope read.");
            var decisions = new List<EvidenceRetentionDecision>();
            WorkerBuildScopeToolCacheRetention.Sweep(fixture.Cache, now, decisions, maxBytes: 1);
            var held = Assert.Single(decisions, decision => decision.Path == entry);
            Assert.Equal(EvidenceRetentionAction.DeferredLocked, held.Action);
            Assert.True(File.Exists(dll));
        }
        finally { release.Set(); }

        var concurrent = capture.Complete(TimeSpan.FromMinutes(10));
        Success(concurrent);
        Assert.Equal(expectedHit, CacheLine(concurrent.Stdout));
        Assert.Empty(BuildVectors(concurrentLog));
        Assert.Equal(ScopeLine(cold.Stdout), ScopeLine(warm.Stdout));
        Assert.Equal(ScopeLine(cold.Stdout), ScopeLine(concurrent.Stdout));
        foreach (var log in new[] { coldLog, warmLog, concurrentLog })
        {
            var vectors = ScopeVectors(log);
            Assert.Equal(2, vectors.Length);
            Assert.All(vectors, vector =>
            {
                var arguments = JsonSerializer.Deserialize<string[]>(vector)!;
                Assert.Equal(dll, arguments[0], ignoreCase: true);
                Assert.Equal(work, arguments[1], ignoreCase: true);
                Assert.Equal(Path.Combine(work, "One.csproj"), arguments[3], ignoreCase: true);
            });
        }

        var afterRelease = new List<EvidenceRetentionDecision>();
        WorkerBuildScopeToolCacheRetention.Sweep(fixture.Cache, now, afterRelease, maxBytes: 1);
        Assert.Equal(EvidenceRetentionAction.Deleted, Assert.Single(afterRelease, decision => decision.Path == entry).Action);
        Assert.False(Directory.Exists(entry));
    }

    private static void AssertClosureEntry(string entry) =>
        Assert.Equal(WorkerBuildScopeToolCacheFixture.ExpectedClosure.Order(StringComparer.Ordinal).ToArray(), EntryFiles(entry));

    private static string[] EntryFiles(string entry) =>
        Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(entry, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private void Success(TestChildProcessCapture.Result result)
    {
        _output.WriteLine(result.Stdout + result.Stderr);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Contains("PASS build: 0 errors", result.Stdout);
    }

    private static string CacheLine(string text) => Assert.Single(text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.StartsWith("scope-tool:", StringComparison.Ordinal)));
    private static string ScopeLine(string text) => Assert.Single(text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.StartsWith("build-scope:", StringComparison.Ordinal)));
    private static string Digest(string line) => Regex.Match(line, @"digest=([a-f0-9]{12})").Groups[1].Value;
    private static string[] BuildVectors(string log) => File.Exists(log) ? File.ReadAllLines(log).Where(line => line.Contains("WorkerBuildScopeTool.csproj", StringComparison.Ordinal)).ToArray() : [];
    private static string[] ScopeVectors(string log) => File.Exists(log) ? File.ReadAllLines(log).Where(line => line.Contains("WorkerBuildScopeTool.dll", StringComparison.Ordinal)).ToArray() : [];
}

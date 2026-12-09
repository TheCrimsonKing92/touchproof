using Xunit;

namespace Mcg.TestAnalyzers.Tests;

public sealed class WallClockAnalyzerTests
{
    [Theory]
    [InlineData("var measured = Timer.StartNew().Elapsed; var ticks = (long)measured.TotalMilliseconds; /* report */Assert.True(ticks < 10);")]
    [InlineData("var before = DateTime.UtcNow; var elapsed = DateTime.UtcNow - before; /* report */Assert.InRange(elapsed.TotalSeconds, 0, 10);")]
    [InlineData("var before = DateTimeOffset.Now; /* report */Assert.True(DateTimeOffset.Now.Subtract(before).Ticks < 10);")]
    [InlineData("var before = Timer.GetTimestamp(); /* report */Assert.True(Timer.GetTimestamp() - before < 10);")]
    [InlineData("/* report */Assert.True(Timer.GetElapsedTime(1).Ticks < 10);")]
    [InlineData("var ticks = Environment.TickCount64; ticks += 1; /* report */Assert.True(ticks < 10);")]
    [InlineData("var ticks = Timer.StartNew().ElapsedTicks; if (ticks > 0) /* report */throw new Exception();")]
    [InlineData("var ticks = Timer.StartNew().ElapsedTicks; var value = ticks > 0 ? /* report */throw new Exception() : 0;")]
    [InlineData("try { throw new Exception(); } catch { var timer = Timer.StartNew(); if (timer.ElapsedTicks > 0) /* report */throw; }")]
    [InlineData("var ticks = Timer.StartNew().ElapsedTicks; Action check = () => /* report */Assert.True(ticks < 10); check();")]
    [InlineData("var ticks = Timer.StartNew().ElapsedTicks; /* report */Assert.Contains(new long[] { 1 }, item => item < ticks);")]
    [InlineData("void Helper() { /* report */Assert.True(Timer.StartNew().ElapsedMilliseconds < 1); } Helper();")]
    [InlineData("/* report */Thread.Sleep(10); Assert.True(true);")]
    [InlineData("/* report */Thread.Sleep(TimeSpan.FromMilliseconds(8) + new TimeSpan(0)); Assert.True(true);")]
    [InlineData("await /* report */Task.Delay(TimeSpan.Zero).ConfigureAwait(false); Assert.True(true);")]
    [InlineData("var delay = /* report */Task.Delay(10); delay.GetAwaiter().GetResult(); Assert.True(true);")]
    [InlineData("try { /* report */Thread.Sleep(10); return; } finally { Assert.True(true); }")]
    [InlineData("using var done = new ManualResetEventSlim(); /* report */done.Wait(TimeSpan.FromSeconds(1));")]
    [InlineData("using var done = new ManualResetEvent(false); Assert.True(/* report */done.WaitOne(10), \"Operation timed out!\");")]
    [InlineData("Assert.True(/* report */SpinWait.SpinUntil(() => true, 10));")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); await /* report */semaphore.WaitAsync(10);")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); var entered = await /* report */semaphore.WaitAsync(TimeSpan.FromSeconds(1)); Assert.True(entered);")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); Assert.True(/* report */semaphore.WaitAsync(10).Result);")]
    [InlineData("using var done = new ManualResetEventSlim(); var signalled = /* report */done.Wait(10); if (Environment.GetCommandLineArgs().Length != 0) return; Assert.True(signalled, \"worker never signalled completion\");")]
    [InlineData("using var done = new ManualResetEventSlim(); var signalled = /* report */done.Wait(10); if (Environment.GetCommandLineArgs().Length != 0) signalled = true; Assert.True(signalled, \"worker never signalled completion\");")]
    public async Task ReportsAtTimingAssertionThrowOrWait(string body)
    {
        var source = WallClockFixture.Method(body);
        var offset = source.IndexOf(WallClockFixture.Marker, StringComparison.Ordinal) + WallClockFixture.Marker.Length;
        var diagnostic = Assert.Single(await WallClockFixture.Analyze(source));
        Assert.Equal(offset, diagnostic.Offset);
        Assert.Equal(new ClockKey(WallClockFixture.Path, "Fixture.Cases.Check()", "MCG0001"), diagnostic.Key);
    }

    [Theory]
    [InlineData("var ticks = Timer.StartNew().ElapsedTicks; Assert.True(true, $\"clock measured {ticks} ticks\");")]
    [InlineData("stored = Timer.StartNew().ElapsedTicks; Assert.True(stored < 10);")]
    [InlineData("Assert.True(Echo(Timer.StartNew().ElapsedTicks) < 10);")]
    [InlineData("Assert.True(new Counter().ElapsedMilliseconds < 10);")]
    [InlineData("var ticks = Timer.StartNew().ElapsedTicks; ticks = 0; Assert.True(ticks < 10);")]
    [InlineData("try { throw new Exception(); } catch { var timer = Timer.StartNew(); if (timer.ElapsedTicks > 0) { if (false) throw; } throw; }")]
    [InlineData("if (Environment.GetCommandLineArgs().Length > 0) { Thread.Sleep(10); return; } Assert.True(true);")]
    [InlineData("if (Environment.GetCommandLineArgs().Length > 0) Thread.Sleep(10); else Assert.True(true);")]
    [InlineData("if (Environment.GetCommandLineArgs().Length > 0) { try { Thread.Sleep(10); return; } finally { Console.WriteLine(); } } Assert.True(true);")]
    [InlineData("var delay = Task.Delay(10); Assert.True(true);")]
    [InlineData("await Task.Delay(Environment.GetCommandLineArgs().Length); Assert.True(true);")]
    [InlineData("Action wait = () => Thread.Sleep(10); Assert.True(true);")]
    [InlineData("using var done = new ManualResetEventSlim(); Assert.True(done.Wait(10), \"worker never signalled completion\");")]
    [InlineData("using var done = new ManualResetEvent(false); var signalled = done.WaitOne(10); Assert.True(signalled, $\"worker never signalled completion for {done}\");")]
    [InlineData("using var first = new ManualResetEventSlim(); using var second = new ManualResetEventSlim(); var signalled = Environment.GetCommandLineArgs().Length != 0 ? first.Wait(10) : second.Wait(10); Assert.True(signalled, \"worker never signalled completion\");")]
    [InlineData("using var done = new ManualResetEventSlim(); for (var attempt = 0; attempt < 3; attempt++) Assert.True(done.Wait(10), \"worker never signalled completion\");")]
    [InlineData("Assert.True(SpinWait.SpinUntil(() => true, 10), \"worker never started processing\");")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); var entered = await semaphore.WaitAsync(10); Assert.True(entered, \"worker never released permit\");")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); Assert.True(await semaphore.WaitAsync(10).ConfigureAwait(false), \"worker never released permit\");")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); Assert.True(semaphore.WaitAsync(10).Result, \"worker never released permit\");")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); var wait = semaphore.WaitAsync(10); Assert.Same(wait, await Task.WhenAny(wait)); Assert.True(await wait, \"worker never released permit\");")]
    [InlineData("using var semaphore = new SemaphoreSlim(0); await semaphore.WaitAsync(CancellationToken.None);")]
    [InlineData("var signal = new TaskCompletionSource(); await signal.Task.WaitAsync(TimeSpan.FromSeconds(1));")]
    [InlineData("var signal = new TaskCompletionSource<bool>(); var result = await signal.Task.WaitAsync(TimeSpan.FromSeconds(1)); Assert.True(result);")]
    public async Task PermitsHangBoundsAndValuesOutsideTheRule(string body)
    {
        Assert.Empty(await WallClockFixture.Analyze(WallClockFixture.Method(body)));
    }

    [Fact]
    public async Task ReportsEachSinkOnceAndUsesTheEnclosingOverload()
    {
        const string source = """
            using System;
            using System.Diagnostics;
            using System.Threading;
            using Xunit;

            namespace Fixture;
            class Cases
            {
                void Check(string text) { Assert.True(true); }
                void Check(int limit)
                {
                    void Local()
                    {
                        Action test = () =>
                        {
                            Thread.Sleep(1);
                            Assert.Equal(Stopwatch.StartNew().ElapsedTicks, (long)Environment.TickCount);
                        };
                        test();
                    }
                    Local();
                }
            }
            """;

        var diagnostics = (await WallClockFixture.Analyze(source)).OrderBy(diagnostic => diagnostic.Offset).ToArray();
        Assert.Equal(2, diagnostics.Length);
        Assert.Equal(source.IndexOf("Thread.Sleep", StringComparison.Ordinal), diagnostics[0].Offset);
        Assert.Equal(source.IndexOf("Assert.Equal", StringComparison.Ordinal), diagnostics[1].Offset);
        Assert.All(diagnostics, diagnostic => Assert.Equal("Fixture.Cases.Check(System.Int32)", diagnostic.Key.Member));
    }
}

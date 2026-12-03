using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class HandleListLaunchedProcessEarlyExitTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact(Skip = "Requires Windows process handles.", SkipUnless = nameof(IsWindows))]
    public async Task EnableRaisingEvents_AfterChildExited_RaisesExitedOnceWithoutThrowing()
    {
        using var child = StartChild("exit /b 7");
        Assert.True(child.WaitForExit(60_000), "The child did not exit before subscription.");

        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        child.Exited += (_, _) =>
        {
            Interlocked.Increment(ref notifications);
            exited.TrySetResult();
        };

        Assert.Null(Record.Exception(() => { child.EnableRaisingEvents = true; }));
        await WaitForExitedAsync(exited.Task);
        Assert.Equal(7, child.ExitCode);

        child.EnableRaisingEvents = true;
        Assert.Equal(1, Volatile.Read(ref notifications));
    }

    [Xunit.Fact(Skip = "Requires Windows process handles.", SkipUnless = nameof(IsWindows))]
    public async Task EnableRaisingEvents_BeforeChildExits_RaisesExitedOnceAfterExitAndDisposes()
    {
        using var child = StartChild("set /p line=& exit /b 9", redirectInput: true);
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = 0;
        child.Exited += (_, _) =>
        {
            if (Interlocked.Increment(ref notifications) != 1) return;

            try { exited.TrySetResult(child.HasExited); }
            catch (Exception exception) { exited.TrySetException(exception); }
        };

        try
        {
            child.EnableRaisingEvents = true;
            child.EnableRaisingEvents = true;
            Assert.False(child.HasExited);
            Assert.Equal(0, Volatile.Read(ref notifications));

            child.StandardInput.WriteLine("go");
            child.StandardInput.Close();
            await WaitForExitedAsync(exited.Task);

            Assert.True(await exited.Task, "Exited was raised before the process handle signaled.");
            Assert.Equal(9, child.ExitCode);
            Assert.Equal(1, Volatile.Read(ref notifications));
        }
        finally
        {
            child.Kill();
        }

        Assert.Null(Record.Exception(child.Dispose));
    }

    [Xunit.Fact(Skip = "Requires Windows process handles.", SkipUnless = nameof(IsWindows))]
    public void StartTime_AfterChildExited_ReturnsCreationTimeWithoutThrowing()
    {
        var beforeLaunch = DateTime.Now;
        using var child = StartChild("exit /b 7");
        Assert.True(child.WaitForExit(60_000), "The child did not exit before reading StartTime.");
        var afterExit = DateTime.Now;

        DateTime startTime = default;
        Assert.Null(Record.Exception(() => { startTime = child.StartTime; }));
        Assert.Equal(DateTimeKind.Local, startTime.Kind);
        Assert.InRange(startTime, beforeLaunch.AddSeconds(-3), afterExit.AddSeconds(3));
        Assert.Equal(7, child.ExitCode);
    }

    private static HandleListLaunchedProcess StartChild(string command, bool redirectInput = false) =>
        HandleListProcessLauncher.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/d /s /c \"{command}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput
        });

    private static async Task WaitForExitedAsync(Task exited)
    {
        try
        {
            await exited.WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException("The child's Exited event was not raised.", exception);
        }
    }
}

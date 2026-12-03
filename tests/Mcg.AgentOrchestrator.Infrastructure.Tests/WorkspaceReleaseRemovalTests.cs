using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns a unique directory and child process, with stdin/stdout signals.
public sealed class WorkspaceReleaseRemovalTests
{
    [Fact]
    public async Task HeldWorkingDirectory_ExhaustsBudgetAndNamesChildHolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var holder = new WorkingDirectoryHolder();
        await holder.StartAsync();

        var error = Assert.Throws<IOException>(() => WorkspaceReleaseRemoval.Remove(
            holder.Root, [holder.Started], TimeSpan.FromMilliseconds(250), afterFailedAttempt: null));

        Assert.Contains(Assert.IsType<IOException>(error.InnerException).HResult & 0xFFFF, new[] { 32, 33 });
        Assert.Matches($@"(?i)\bholder image=powershell(?:\.exe)? pid={holder.Process.Id} ", error.Message);
        Assert.Contains($"started pid={holder.Process.Id} exited=false", error.Message);
        Assert.False(holder.Process.HasExited);
        Assert.True(Directory.Exists(holder.Root));
    }

    [Fact]
    public async Task ReleasedWorkingDirectory_Removes()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var holder = new WorkingDirectoryHolder();
        await holder.StartAsync();
        await holder.ReleaseAsync();
        Assert.True(Directory.Exists(holder.Root));

        WorkspaceReleaseRemoval.Remove(holder.Root, [holder.Started]);

        Assert.False(Directory.Exists(holder.Root));
    }

    [Fact]
    public async Task WorkingDirectoryReleasedAfterFirstFailure_Removes()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var holder = new WorkingDirectoryHolder();
        await holder.StartAsync();
        var releasedAfterFailure = false;

        await Task.Run(() => WorkspaceReleaseRemoval.Remove(holder.Root, [holder.Started], TimeSpan.FromSeconds(10), (attempt, _) =>
        {
            if (attempt != 1) return;
            holder.ReleaseAsync().GetAwaiter().GetResult();
            releasedAfterFailure = true;
        }));

        Assert.True(releasedAfterFailure, "The child was never released after a failed removal attempt.");
        Assert.False(Directory.Exists(holder.Root));
    }

    private sealed class WorkingDirectoryHolder : IAsyncDisposable
    {
        private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
        private Process? _child;
        private Task<string> _output = null!;
        private Task<string> _error = null!;

        internal string Root { get; } = Directory.CreateTempSubdirectory("workspace-release-").FullName;
        internal Process Process => _child ?? throw new InvalidOperationException("The working-directory holder has not started.");
        internal WorkspaceReleaseRemoval.StartedProcess Started => new(Process.Id, Process);

        internal async Task StartAsync()
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var start = new ProcessStartInfo(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Root,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP" })
                if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;

            // The literal path also lets LockAttribution match this child via its command-line fallback.
            var directory = Root.Replace("'", "''");
            var script = "$ErrorActionPreference='Stop';" +
                $"if ([Environment]::CurrentDirectory -ne '{directory}') {{throw 'Unexpected working directory'}};" +
                "[Console]::WriteLine('held');" +
                "if ([Console]::ReadLine() -eq 'release') {[Console]::WriteLine('released')}";
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
                start.ArgumentList.Add(arg);

            _child = ProcessTreeGuiSuppression.Start(start);
            _ = Process.SafeHandle;
            _error = Process.StandardError.ReadToEndAsync();
            string? ready;
            try
            {
                ready = await Process.StandardOutput.ReadLineAsync().WaitAsync(HangGuard);
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException("The working-directory holder did not signal 'held'.", error);
            }

            _output = Process.StandardOutput.ReadToEndAsync();
            if (ready is null)
                throw new InvalidOperationException($"The working-directory holder exited before signaling 'held'. {await _error.WaitAsync(HangGuard)}");
            Assert.Equal("held", ready);
        }

        internal async Task ReleaseAsync()
        {
            await Process.StandardInput.WriteLineAsync("release");
            await Process.StandardInput.FlushAsync();
            await WaitForExitAsync(Process);
            Assert.Equal("released", (await _output.WaitAsync(HangGuard)).TrimEnd());
            Assert.Equal(string.Empty, await _error.WaitAsync(HangGuard));
            Assert.Equal(0, Process.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_child is { } child)
                {
                    child.StandardInput.Close();
                    try
                    {
                        await WaitForExitAsync(child);
                    }
                    catch (TimeoutException)
                    {
                        try { child.Kill(); }
                        catch (InvalidOperationException) when (child.HasExited) { }
                        await WaitForExitAsync(child);
                        throw;
                    }
                }
            }
            finally
            {
                try { WorkspaceReleaseRemoval.Remove(Root, _child is null ? [] : [Started]); }
                finally { _child?.Dispose(); }
            }
        }

        private static async Task WaitForExitAsync(Process child)
        {
            try
            {
                await child.WaitForExitAsync().WaitAsync(HangGuard);
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"The working-directory holder pid={child.Id} did not exit after stdin release.", error);
            }
        }
    }
}

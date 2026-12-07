using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AssemblyTempRootCleanupHolderReportTests
{
    [Fact]
    public async Task FailedCleanup_WritesHolderBeforeFailureDiagnostic()
    {
        var root = Root();
        using var writer = new StringWriter();
        var fixture = Fixture(root, writer);

        await fixture.DisposeAsync();

        var lines = writer.ToString().Split(Environment.NewLine);
        var holder = Assert.Single(lines,
            value => value.StartsWith("assembly-temp-cleanup-holder pid=424242 ", StringComparison.Ordinal));
        var failure = Assert.Single(lines,
            value => value.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix, StringComparison.Ordinal));
        Assert.True(Array.IndexOf(lines, holder) < Array.IndexOf(lines, failure));
        Assert.Contains("match=cmd", holder);
        Assert.Contains("parent_pid=31337 parent_live=false", holder);
        var message = AssemblyCleanupFailureDiagnosticTests.ReadField(failure, "message");
        Assert.StartsWith("Assembly temp-root cleanup failed for", message);
        Assert.Contains("pid=424242", message);
    }

    [Fact]
    public async Task FailedCleanup_WritesModuleOnlyHolderPidAndImage()
    {
        var root = Root();
        var modulePath = Path.Combine(root, "analyzers", "xunit.analyzers.dll");
        using var writer = new StringWriter();
        var fixture = Fixture(root, writer, Process(424242) with { Name = "vbcscompiler.exe" },
            pid => pid == 424242 ? [modulePath] : []);

        await fixture.DisposeAsync();

        var lines = writer.ToString().Split(Environment.NewLine);
        var holder = Assert.Single(lines,
            line => line.StartsWith("assembly-temp-cleanup-holder pid=424242 ", StringComparison.Ordinal));
        Assert.Contains("image=\"vbcscompiler.exe\" match=mod", holder);
        Assert.Equal(modulePath, AssemblyCleanupFailureDiagnosticTests.ReadField(holder, "module"));
        var failure = Assert.Single(lines,
            line => line.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix, StringComparison.Ordinal));
        var message = AssemblyCleanupFailureDiagnosticTests.ReadField(failure, "message");
        Assert.Contains("pid=424242 parent=0 image=vbcscompiler.exe", message);
        Assert.Contains($"module={modulePath} cmd=", message);
    }

    [Fact]
    public async Task FailedCleanup_HolderWriterThrows_StillWritesFailureDiagnostic()
    {
        using var writer = new FailingWriter("assembly-temp-cleanup-holder");
        var fixture = Fixture(Root(), writer);

        await fixture.DisposeAsync();

        Assert.True(writer.WriteAttempted);
        var failure = Assert.Single(writer.ToString().Split(Environment.NewLine),
            value => value.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix, StringComparison.Ordinal));
        var message = AssemblyCleanupFailureDiagnosticTests.ReadField(failure, "message");
        Assert.StartsWith("Assembly temp-root cleanup failed for", message);
        Assert.Contains("pid=424242", message);
        Assert.Contains("hresult=0x80070020, attempts=6", message);
    }

    [Fact]
    public async Task FailedCleanup_FailureWriterThrows_CompletesNormally()
    {
        using var writer = new FailingWriter(AssemblyCleanupFailureDiagnostic.Prefix);
        var fixture = Fixture(Root(), writer);

        await fixture.DisposeAsync();

        Assert.True(writer.WriteAttempted);
    }

    [Fact]
    public void Describe_CwdInsideRoot_ExcludesSiblingAndCountsDeniedRead()
    {
        var root = Root();
        var nested = Path.Combine(root, "nested");
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root,
            () => Snapshot(Process(1), Process(2), Process(3)), pid => pid switch
            {
                1 => new(nested, ProcessCurrentDirectoryStatus.Available),
                2 => new(root + "-sibling", ProcessCurrentDirectoryStatus.Available),
                _ => new(null, ProcessCurrentDirectoryStatus.AccessDenied, 5)
            });

        var holder = Assert.Single(report.Holders);
        Assert.Equal(1, holder.ProcessId);
        Assert.Equal("cwd", holder.Match);
        Assert.Equal(nested, holder.CurrentDirectory);
        Assert.DoesNotContain(report.DiagnosticLines, line => line.Contains("pid=2 ", StringComparison.Ordinal));
        Assert.Equal(1, report.UnreadableCurrentDirectoryCount);
        Assert.Contains("assembly-temp-cleanup-holder summary snapshot=complete unreadable_cwd_count=1", report.DiagnosticLines);
    }

    [Fact]
    public void Describe_RootItself_CwdWinsAndParentIsLive()
    {
        var root = Root();
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root,
            () => Snapshot(Process(1, root) with { ParentProcessId = 2, ExecutablePath = root }, Process(2)),
            pid => new(pid == 1 ? root + Path.DirectorySeparatorChar : Path.GetTempPath(), ProcessCurrentDirectoryStatus.Available));

        var holder = Assert.Single(report.Holders);
        Assert.Equal("cwd", holder.Match);
        Assert.Equal("true", holder.ParentLive);
        Assert.Contains($"pid=1 parent=2 image=shell.exe cmd={root}", report.MessageText);
    }

    [Fact]
    public void Describe_ReaderThrows_ReportsUnreadableWithoutThrowing()
    {
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(Root(),
            () => Snapshot(Process(1)), _ => throw new IOException("denied"));
        Assert.Empty(report.Holders);
        Assert.Equal(1, report.UnreadableCurrentDirectoryCount);
        Assert.StartsWith("assembly-temp-cleanup-holder none root=", report.DiagnosticLines[0]);
    }

    [Fact]
    public void Describe_IncompleteSnapshot_ReportsUnknownParentAndBoundsCommand()
    {
        var root = Root();
        var command = root + "\r\n" + new string('x', 700);
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root,
            () => new ProcessCommandLineSnapshot(Snapshot(Process(1, command)).Records,
                new ProcessInspectionFailure(ProcessInspectionStatus.AccessDenied, 5, "inspect-process")),
            _ => new(null, ProcessCurrentDirectoryStatus.AccessDenied));

        var line = report.DiagnosticLines[0];
        Assert.Equal("unknown", Assert.Single(report.Holders).ParentLive);
        Assert.Contains("match=cmd cwd=none", line);
        Assert.Contains("...\" cmd_truncated=true", line);
        Assert.DoesNotContain('\r', line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain(new string('x', 512), line);
        Assert.Contains("assembly-temp-cleanup-holder summary snapshot=incomplete unreadable_cwd_count=1", report.DiagnosticLines);
    }

    [Fact]
    public void Describe_SnapshotThrows_ReportsUnavailable()
    {
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(Root(),
            () => throw new IOException("snapshot denied"));
        Assert.Contains("process snapshot unavailable: IOException: snapshot denied", report.MessageText);
        Assert.Contains("assembly-temp-cleanup-holder summary snapshot=unavailable unreadable_cwd_count=0", report.DiagnosticLines);
    }

    [Fact]
    public void Describe_ModuleOnlyHolder_ReportsFirstMatchingModuleInBothOutputs()
    {
        var root = Root();
        var first = Path.Combine(root, "VBCSCompiler", "AnalyzerAssemblyLoader", "z.dll");
        var second = Path.Combine(root, "VBCSCompiler", "AnalyzerAssemblyLoader", "a.dll");
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root, () => Snapshot(Process(1)),
            _ => new(Path.GetTempPath(), ProcessCurrentDirectoryStatus.Available),
            _ => [Path.Combine(root + "-sibling", "outside.dll"), first, second]);

        var holder = Assert.Single(report.Holders);
        Assert.Equal(1, holder.ProcessId);
        Assert.Equal("mod", holder.Match);
        Assert.Equal(first, holder.ModulePath);
        var line = report.DiagnosticLines[0];
        Assert.Contains("match=mod", line);
        Assert.Equal(first, AssemblyCleanupFailureDiagnosticTests.ReadField(line, "module"));
        Assert.Contains("module_truncated=false", line);
        Assert.Contains($"module={first} cmd=", report.MessageText);
    }

    [Fact]
    public void Describe_LongModulePath_IsBoundedInBothOutputs()
    {
        var root = Root();
        var segments = Enumerable.Repeat(new string('x', 100), 6).Prepend(root).Append("tail.dll");
        var modulePath = Path.Combine(segments.ToArray());
        var limit = AssemblyTempRootCleanupHolderDiagnostics.MaximumCommandLineLength;
        var expected = modulePath[..(limit - 3)] + "...";

        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root, () => Snapshot(Process(1)),
            _ => new(null, ProcessCurrentDirectoryStatus.AccessDenied), _ => [modulePath]);

        var line = report.DiagnosticLines[0];
        Assert.Contains("match=mod", line);
        Assert.Equal(expected, AssemblyCleanupFailureDiagnosticTests.ReadField(line, "module"));
        Assert.Contains("module_truncated=true", line);
        Assert.Contains($"module={expected} cmd=", report.MessageText);
    }

    [Fact]
    public void Describe_ExistingMatches_PreserveLabelsAndMessagesWithoutReadingModules()
    {
        var root = Root();
        var cwd = Path.Combine(root, "working");
        var executable = Path.Combine(root, "shell.exe");
        var command = $"shell -Command {root}";
        var inspected = new List<int>();
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root,
            () => Snapshot(Process(1), Process(2, command) with { ExecutablePath = executable },
                Process(3) with { ExecutablePath = executable }),
            pid => new(pid == 1 ? cwd : Path.GetTempPath(), ProcessCurrentDirectoryStatus.Available),
            pid =>
            {
                inspected.Add(pid);
                return [Path.Combine(root, "loaded.dll")];
            });

        Assert.Empty(inspected);
        Assert.Equal(new[] { "cwd", "cmd", "exe" }, report.Holders.Select(holder => holder.Match));
        Assert.DoesNotContain(report.DiagnosticLines, line => line.Contains("module=", StringComparison.Ordinal));
        Assert.Equal(string.Join(Environment.NewLine,
            $"pid=1 parent=0 image=shell.exe cwd={cwd} cmd=shell -Command ready",
            $"pid=2 parent=0 image=shell.exe cmd={command}",
            "pid=3 parent=0 image=shell.exe cmd=shell -Command ready"), report.MessageText);
    }

    [Fact]
    public void Describe_ModuleReaderFailures_DiscardPartialResultsAndContinue()
    {
        var root = Root();
        var modulePath = Path.Combine(root, "loaded.dll");
        var inspected = new List<int>();
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root,
            () => Snapshot(Process(1), Process(2), Process(3)),
            _ => new(null, ProcessCurrentDirectoryStatus.AccessDenied), ReadModules);

        Assert.Equal(new[] { 1, 2, 3 }, inspected);
        var holder = Assert.Single(report.Holders);
        Assert.Equal(3, holder.ProcessId);
        Assert.Equal("mod", holder.Match);
        Assert.StartsWith("assembly-temp-cleanup-holder pid=3 ", report.DiagnosticLines[0]);

        IEnumerable<string> ReadModules(int pid)
        {
            inspected.Add(pid);
            return pid switch
            {
                1 => throw new IOException("module access denied"),
                2 => FailAfterMatch(),
                _ => [modulePath],
            };
        }

        IEnumerable<string> FailAfterMatch()
        {
            yield return modulePath;
            throw new IOException("module enumeration failed");
        }
    }

    [Fact]
    public void Describe_NoMatchingModules_PreservesNoHolderReport()
    {
        var root = Root();
        var inspected = new List<int>();
        var report = AssemblyTempRootCleanupHolderDiagnostics.Describe(root,
            () => Snapshot(Process(1), Process(2), Process(3),
                Process(4) with { Status = ProcessInspectionStatus.DeadOrRecycled }, Process(5)),
            pid => new(null, pid == 5 ? ProcessCurrentDirectoryStatus.ProcessExited : ProcessCurrentDirectoryStatus.AccessDenied),
            ReadModules);

        Assert.Equal(new[] { 1, 2, 3 }, inspected);
        Assert.Empty(report.Holders);
        Assert.StartsWith("assembly-temp-cleanup-holder none root=", report.DiagnosticLines[0]);
        Assert.Equal($"no live process command line or executable path contains '{root}'", report.MessageText);

        IEnumerable<string>? ReadModules(int pid)
        {
            inspected.Add(pid);
            return pid switch
            {
                1 => null,
                2 => [],
                3 => [Path.Combine(root + "-sibling", "outside.dll"), Path.Combine(Path.GetTempPath(), "outside.dll")],
                _ => [Path.Combine(root, "loaded.dll")],
            };
        }
    }

    private static AssemblyTempRootCleanupFixture Fixture(string root, TextWriter writer,
        ProcessInspectionRecord? process = null, Func<int, IEnumerable<string>?>? moduleReader = null) =>
        new(() => TempRootDeleteOutcome.Failure(root, "IOException", Path.Combine(root, "held"),
            0, "in use", unchecked((int)0x80070020), 6), writer,
            () => Snapshot(process ?? (Process(424242, root) with { ParentProcessId = 31337 })),
            _ => new(Path.GetTempPath(), ProcessCurrentDirectoryStatus.Available), moduleReader: moduleReader);

    private static string Root() => Path.Combine(Path.GetTempPath(), "holder-report-" + Guid.NewGuid().ToString("N"));
    private static ProcessInspectionRecord Process(int pid, string command = "shell -Command ready") =>
        new(pid, 0, "shell.exe", "shell.exe", null, command, ProcessInspectionStatus.Available);
    private static ProcessCommandLineSnapshot Snapshot(params ProcessInspectionRecord[] records) =>
        new(records.ToDictionary(process => process.ProcessId));

    private sealed class FailingWriter(string prefix) : StringWriter
    {
        public bool WriteAttempted { get; private set; }

        public override void WriteLine(string? value)
        {
            if (value?.StartsWith(prefix, StringComparison.Ordinal) == true)
            {
                WriteAttempted = true;
                throw new IOException("writer closed");
            }

            base.WriteLine(value);
        }
    }
}

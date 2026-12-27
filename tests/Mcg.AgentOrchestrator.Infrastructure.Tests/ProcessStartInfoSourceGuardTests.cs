public sealed class ProcessStartInfoSourceGuardTests
{
    [Fact(DisplayName = "Test process starts opt out of visible console windows")]
    public void TestProcessStartsOptOutOfVisibleConsoleWindows()
    {
        var testRoot = FindTestRoot();
        var snapshot = RepositorySourceSnapshotCache.Get(Path.GetDirectoryName(Path.GetDirectoryName(testRoot))!);
        var offenders = new List<string>();

        foreach (var file in SourceFiles(testRoot))
        {
            var relativePath = Path.GetRelativePath(testRoot, file);
            var lines = snapshot.GetLines(file);
            offenders.AddRange(FindOffenders(relativePath, lines));
        }

        Assert.True(
            offenders.Count == 0,
            "Test-side process starts must set CreateNoWindow=true or request a hidden/no-new PowerShell window. Offenders: " + string.Join(", ", offenders) +
            " C# launch code that a test compiles and runs must live in a real .cs file under the test tree; launch patterns inside string literals or comments are not scanned.");
    }

    internal static IEnumerable<string> SourceFiles(string testRoot) =>
        RepositorySourceSnapshotCache.Get(Path.GetDirectoryName(Path.GetDirectoryName(testRoot))!).EnumerateFiles(testRoot)
            .Where(file => !Path.GetFileName(file).Equals(nameof(ProcessStartInfoSourceGuardTests) + ".cs", StringComparison.Ordinal));

    internal static IEnumerable<string> FindOffenders(string relativePath, IReadOnlyList<string> lines)
    {
        var codeMasks = CSharpSourceLaunchPatternScanner.ClassifyCode(lines);
        for (var index = 0; index < lines.Count; index++)
        {
            if (IntroducesStartProcessCommand(lines[index]))
            {
                var startProcessEnd = Math.Min(lines.Count, index + 8);
                var startProcessWindow = string.Join('\n', lines.Skip(index).Take(startProcessEnd - index));
                if (!startProcessWindow.Contains("MCG_ALLOW_DEFAULT_WINDOW_SETTINGS_PROBE", StringComparison.Ordinal) &&
                    !startProcessWindow.Contains("-NoNewWindow", StringComparison.Ordinal) &&
                    !startProcessWindow.Contains("-WindowStyle Hidden", StringComparison.Ordinal))
                {
                    yield return $"{relativePath}:{index + 1} (Start-Process)";
                }
            }

            if (!IntroducesProcessStartInfo(lines[index], codeMasks[index]))
            {
                continue;
            }

            var end = Math.Min(lines.Count, index + 30);
            var sourceWindow = string.Join('\n', lines.Skip(index).Take(end - index));
            if (sourceWindow.Contains("MCG_ALLOW_DEFAULT_WINDOW_SETTINGS_PROBE", StringComparison.Ordinal))
            {
                continue;
            }

            if (!sourceWindow.Contains("CreateNoWindow", StringComparison.Ordinal))
            {
                yield return $"{relativePath}:{index + 1}";
            }
        }
    }

    private static bool IntroducesProcessStartInfo(string line, bool[] isCode)
    {
        return CSharpSourceLaunchPatternScanner.ContainsCSharpLaunchInCode(line, isCode)
            || line.Contains("ProcessStartInfo]::new", StringComparison.Ordinal)
            || line.Contains("UseShellExecute = $false", StringComparison.Ordinal);
    }

    private static bool IntroducesStartProcessCommand(string line)
    {
        return line.Contains("Start-Process", StringComparison.Ordinal) &&
            !line.Contains("\"Start-Process\"", StringComparison.Ordinal);
    }

    private static string FindTestRoot() => Path.Combine(VerifiedRepositoryRoot.Find(), "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
}

internal static class RepoProcessAppOutputPathBudget
{
    internal const int WindowsPowerShellMaxPath = 260;

    // resolve-run-dir.ps1 uses TEMP\mcg-run\v2. Published and repair paths use the
    // full SHA-256 digest. Staging and trash use their prefix, PID and GUID instead.
    private const string RunDirectoryBaseSuffix = @"\mcg-run\v2\";
    private const int PublishedLeafLength = 64;
    private const int ProcessIdMaxLength = 10;
    private const int GuidLength = 32;
    private static readonly int RunDirectoryFilePrefixLength = RunDirectoryBaseSuffix.Length +
        Math.Max(PublishedLeafLength, Math.Max(".staging-".Length, ".trash-".Length) + ProcessIdMaxLength + 1 + GuidLength) +
        1;

    internal static IEnumerable<string> ListStagedFiles(string stagedRoot) =>
        Directory.EnumerateFiles(stagedRoot, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(stagedRoot, file).Replace('/', '\\'));

    internal static Result Evaluate(int scratchRootLength, IEnumerable<string> stagedRelativePaths)
    {
        var deepestStagedFile = stagedRelativePaths
            .OrderByDescending(path => path.Length)
            .ThenBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault() ?? throw new ArgumentException("The staged App output contains no files.", nameof(stagedRelativePaths));

        return new Result(scratchRootLength + RunDirectoryFilePrefixLength + deepestStagedFile.Length, deepestStagedFile);
    }

    internal sealed record Result(int LongestFullPathLength, string DeepestStagedFile)
    {
        internal bool WithinLimit => LongestFullPathLength < WindowsPowerShellMaxPath;
    }
}

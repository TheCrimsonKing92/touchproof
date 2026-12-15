using Mcg.AgentOrchestrator.Infrastructure;

// Each row owns its repository, child Git environment and synchronous launch observer.
public sealed class GitCleanEolConversionParityTests
{
    [Theory]
    [InlineData("auto", "*.txt text=auto", "one\r\ntwo\r\n", true)]
    [InlineData("auto-eol-lf", "*.txt text=auto eol=lf", "one\r\ntwo\r\n", true)]
    [InlineData("mixed", "*.txt text=auto", "one\r\ntwo\n", true)]
    [InlineData("lone-cr", "*.txt text=auto", "a\rb\r\ncd\n", false)]
    [InlineData("binary", "*.txt text=auto", "\0ne\r\ntw\n", false)]
    [InlineData("nonprintable", "*.txt text=auto", "a\u007fb\r\ncd\n", false)]
    [InlineData("trailing-substitute", "*.txt text=auto", "one\r\ntwo\r\n\u001a", true)]
    [InlineData("eol-crlf", "*.txt eol=crlf", "one\r\ntwo\r\n", true)]
    [InlineData("no-text", "*.txt -text", "ab\r\ncd\r\n", false)]
    [InlineData("no-text-over-eol", "*.txt eol=lf\n*.txt -text", "ab\r\ncd\r\n", false)]
    [InlineData("explicit-text", "*.txt text", "one\r\ntwo\r\n", true)]
    [InlineData("eol-lf", "*.txt eol=lf", "one\r\ntwo\r\n", true)]
    [InlineData("auto-eol-crlf", "*.txt text=auto eol=crlf", "one\r\ntwo\r\n", true)]
    [InlineData("autocrlf-true", "", "one\r\ntwo\r\n", true)]
    [InlineData("autocrlf-input", "", "one\r\ntwo\r\n", true)]
    [InlineData("autocrlf-false-over-true", "", "ab\r\ncd\r\n", false)]
    [InlineData("unspecified", "", "ab\r\ncd\r\n", false)]
    [InlineData("reset", "*.txt text\n*.txt !text", "ab\r\ncd\r\n", false)]
    [InlineData("last-line", "*.txt -text\n*.txt text", "one\r\ntwo\r\n", true)]
    [InlineData("root-anchored", "/tracked.txt text", "one\r\ntwo\r\n", true)]
    [InlineData("directory-pattern", "tracked.txt/ text", "ab\r\ncd\r\n", false)]
    [InlineData("global", "", "one\r\ntwo\r\n", true)]
    [InlineData("global-diff", "*.txt text=auto", "one\r\ntwo\r\n", true)]
    [InlineData("diff-with-text", "*.txt diff=astextplain text=auto", "one\r\ntwo\r\n", true)]
    [InlineData("root-override", "*.txt text", "one\r\ntwo\r\n", true)]
    [InlineData("root-relative", "nested/*.txt text=auto", "one\r\ntwo\r\n", true)]
    [InlineData("nested-override", "nested/*.txt -text", "one\r\ntwo\r\n", true)]
    [InlineData("unrelated-nested-binary", "*.txt text=auto", "one\r\ntwo\r\n", true)]
    [InlineData("info-override", "*.txt text=auto", "one\r\ntwo\r\n", true)]
    [InlineData("ignore-case", "*.TXT text", "one\r\ntwo\r\n", true)]
    public void StatDirtyFile_MatchesGitWithoutDeclining(string shape, string attributes, string working, bool clean)
    {
        using var fixture = new WorktreeTreeDigestFixture(
            globalConfig: shape == "autocrlf-false-over-true" ? "[core]\nautocrlf = true\n" : "");
        var path = shape is "root-relative" or "nested-override" or "info-override" ? "nested/sample.txt" : "tracked.txt";
        Write(fixture.Repo, ".gitattributes", attributes + "\n");
        switch (shape)
        {
            case "autocrlf-true": fixture.Git("config", "core.autocrlf", "true"); break;
            case "autocrlf-input": fixture.Git("config", "core.autocrlf", "input"); break;
            case "autocrlf-false-over-true": fixture.Git("config", "core.autocrlf", "false"); break;
            case "global": Write(fixture.Root, "git/attributes", "*.txt text=auto\n"); break;
            case "global-diff": Write(fixture.Root, "git/attributes", "*.doc diff=astextplain\n"); break;
            case "root-override": Write(fixture.Root, "git/attributes", "*.txt -text\n"); break;
            case "nested-override": Write(fixture.Repo, "nested/.gitattributes", "/sample.txt text\n"); break;
            case "unrelated-nested-binary":
                Write(fixture.Repo, "nested/.gitattributes", "*.gcdump binary\n");
                Write(fixture.Repo, "nested/sample.gcdump", "sample\n");
                break;
            case "info-override":
                Write(fixture.Repo, "nested/.gitattributes", "*.txt -text\n");
                Write(fixture.Repo, ".git/info/attributes", "nested/sample.txt text\n");
                break;
            case "ignore-case": fixture.Git("config", "core.ignorecase", "true"); break;
        }

        var lf = shape == "trailing-substitute" ? "one\ntwo\n\u001a" : "one\ntwo\n";
        var expected = SeedAndReadGit(fixture, path, lf, working, clean);
        AssertParity(fixture, path, expected, requireDirect: true);
    }

    [Theory]
    [InlineData("filter=demo")]
    [InlineData("ident")]
    [InlineData("working-tree-encoding=UTF-8")]
    [InlineData("binary")]
    [InlineData("crlf")]
    public void UnmodeledAttribute_MatchesGitOrDeclines(string attribute)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: attribute == "filter=demo"
            ? "[filter \"demo\"]\nclean = cat\nsmudge = cat\n" : "");
        const string path = "tracked.txt";
        Write(fixture.Repo, ".gitattributes", $"*.txt {attribute}\n");
        var expected = SeedAndReadGit(fixture, path, "one\ntwo\n", "ab\r\ncd\r\n", clean: false);
        AssertParity(fixture, path, expected, requireDirect: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SystemTextDefault_AppliesUnlessOverriddenByGlobal(bool globalOverride)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "System attribute discovery requires Git for Windows.");
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "");
        const string path = "tracked.txt";
        const string systemRules = "*.txt text=auto\n";
        var globalRules = globalOverride ? "*.txt -text\n" : "";
        var globalPath = Path.Combine(fixture.Root, "git", "attributes");
        Write(fixture.Repo, ".gitattributes", "");
        // Preserve Git's precedence in the oracle without changing the installed system file.
        Write(fixture.Root, "git/attributes", systemRules + globalRules);
        var expected = SeedAndReadGit(fixture, path, "one\ntwo\n", "one\r\ntwo\r\n", clean: !globalOverride);
        var indexId = fixture.Git("ls-files", "--stage", "--", path).Split(' ')[1];
        var common = Path.Combine(fixture.Repo, ".git");
        string? EnvironmentValue(string name) => name == "GIT_ATTR_NOSYSTEM" ? "0" : fixture.ReadEnvironment(name);
        var conversion = new GitCleanEolConversion(fixture.Repo, common, EnvironmentValue, [path],
            _ => false, ignoreCase: false, autoCrlf: false, ReadAttributes, () => true);

        Assert.True(WorktreeDirtyTreeHasher.TryHashBlob(Path.Combine(fixture.Repo, path), indexId.Length,
            out var hash, conversion, path, indexId, out var hadCr));
        Assert.True(hadCr);
        Assert.Equal(expected.Hash, hash);

        bool ReadAttributes(string source, out string contents)
        {
            contents = source == globalPath ? globalRules :
                Path.GetFileName(source) == "gitattributes" ? systemRules : "";
            return true;
        }
    }

    [Fact]
    public void AutoWithCrLfIndex_PreservesIndexedBytes()
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "");
        const string path = "tracked.txt";
        const string bytes = "one\r\ntwo\r\n";
        Write(fixture.Repo, ".gitattributes", "*.txt -text\n");
        Write(fixture.Repo, path, bytes);
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "seed CRLF blob");
        Assert.Equal(bytes, fixture.Git("cat-file", "blob", ":" + path));
        Write(fixture.Repo, ".gitattributes", "*.txt text=auto\n");
        fixture.Git("add", ".gitattributes");
        fixture.Git("commit", "-m", "enable auto without renormalizing");
        MarkStatDirty(fixture, path);
        Assert.Empty(fixture.Git("--no-optional-locks", "status", "--porcelain=v2", "-z"));
        AssertParity(fixture, path, (fixture.OriginalDigest(), [], ""), requireDirect: true);
    }

    [Fact]
    public void SizeChangedCrLfDeclinesEvenWhenCleanHashMatches()
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "");
        const string path = "tracked.txt";
        Write(fixture.Repo, ".gitattributes", "*.txt text=auto\n");
        fixture.Git("add", ".gitattributes");
        fixture.Git("commit", "-m", "enable auto for LF index");
        var indexId = fixture.Git("ls-files", "--stage", "--", path).Split(' ')[1];
        Write(fixture.Repo, path, "one\r\ntwo\r\n");
        MarkStatDirty(fixture, path);
        Assert.Equal(indexId, fixture.Git("hash-object", "--path=" + path, "--", path).Trim());

        AssertTrackedBlobDecline(fixture);
        Assert.Equal(fixture.OriginalDigest(), fixture.Compute());
        Assert.Contains(fixture.Launches, launch => launch.Arguments[0] == "status");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreadableConversionPrerequisiteRetainsTrackedBlobDecline(bool corruptObject)
    {
        using var fixture = new WorktreeTreeDigestFixture(globalConfig: "");
        const string path = "tracked.txt";
        Write(fixture.Repo, ".gitattributes", "*.txt -text\n");
        Write(fixture.Repo, path, "one\r\ntwo\r\n");
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "seed CRLF blob");
        Write(fixture.Repo, ".gitattributes", "*.txt text=auto\n");
        fixture.Git("add", ".gitattributes");
        fixture.Git("commit", "-m", "enable auto without renormalizing");
        MarkStatDirty(fixture, path);
        if (corruptObject)
        {
            var indexId = fixture.Git("ls-files", "--stage", "--", path).Split(' ')[1];
            var objectPath = Path.Combine(fixture.Repo, ".git", "objects", indexId[..2], indexId[2..]);
            File.SetAttributes(objectPath, FileAttributes.Normal);
            File.WriteAllText(objectPath, "invalid zlib data");
        }
        else Write(fixture.Repo, ".git/info/attributes", "\0");

        AssertTrackedBlobDecline(fixture);
    }

    private static void AssertTrackedBlobDecline(WorktreeTreeDigestFixture fixture)
    {
        foreach (var reportStatus in new[] { false, true })
        {
            Assert.False(Scan(fixture, reportStatus, out var result));
            Assert.Null(result);
            Assert.EndsWith(": tracked blob hash or carriage return", WorktreeChangeSetScanner.LastDeclineReason);
        }
    }

    private static (string Digest, string[] Changed, string Hash) SeedAndReadGit(WorktreeTreeDigestFixture fixture,
        string path, string lf, string working, bool clean)
    {
        // For clean conversion rows, record the checkout's original size in the index.
        Write(fixture.Repo, path, clean ? working : lf);
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "seed LF index");
        Assert.Equal(lf, fixture.Git("cat-file", "blob", ":" + path));
        var indexId = fixture.Git("ls-files", "--stage", "--", path).Split(' ')[1];
        if (!clean) Write(fixture.Repo, path, working);
        MarkStatDirty(fixture, path);

        var hash = fixture.Git("hash-object", "--path=" + path, "--", path).Trim();
        Assert.Equal(clean, indexId == hash);
        var status = fixture.Git("--no-optional-locks", "status", "--porcelain=v2", "-z", "--untracked-files=all");
        var changed = status.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(record =>
        {
            Assert.StartsWith("1 .M ", record);
            return record.Split(' ', 9)[8];
        }).ToArray();
        Assert.Equal(indexId == hash ? [] : new[] { path }, changed);
        return (fixture.OriginalDigest(), changed, hash);
    }

    private static void AssertParity(WorktreeTreeDigestFixture fixture, string path,
        (string Digest, string[] Changed, string Hash) expected, bool requireDirect)
    {
        var indexPath = Path.Combine(fixture.Repo, ".git", "index");
        var before = File.ReadAllBytes(indexPath);
        var planned = CheckScan(reportStatus: false, out var plan);
        if (planned)
        {
            var result = Assert.IsType<WorktreeChangeSetScanner.Result>(plan);
            Assert.Equal(expected.Changed, result.Touched.Keys.ToArray());
            if (expected.Changed.Length != 0)
                Assert.Equal(new WorktreeDirtyTreeHasher.Entry("100644", expected.Hash), result.PreparedEntries[path]);
            Assert.True(WorktreeDirtyTreeHasher.TryCompute(fixture.Repo, result, out var tree));
            Assert.Equal(expected.Digest, "wbc1:git-tree:" + tree);
        }

        if (CheckScan(reportStatus: true, out var report))
        {
            var status = Assert.IsType<WorktreeChangeSetScanner.StatusSnapshot>(report!.Status);
            Assert.Empty(status.Untracked);
            Assert.Equal(expected.Changed.Select(changed => new WorktreeChangeSetScanner.StatusEntry(changed, ' ', 'M')),
                status.Tracked);
        }

        Assert.Equal(expected.Digest, fixture.Compute());
        if (planned)
        {
            Assert.All(fixture.Launches, launch => Assert.Equal("ls-tree", launch.Arguments[0]));
            Assert.InRange(fixture.Launches.Count, 0, 1);
        }
        else Assert.Contains(fixture.Launches, launch => launch.Arguments[0] == "status");
        Assert.Equal(before, File.ReadAllBytes(indexPath));

        bool CheckScan(bool reportStatus, out WorktreeChangeSetScanner.Result? result)
        {
            var succeeded = Scan(fixture, reportStatus, out result);
            var reason = WorktreeChangeSetScanner.LastDeclineReason;
            if (requireDirect) Assert.True(succeeded, reason);
            if (succeeded) Assert.Null(reason);
            else
            {
                Assert.Null(result);
                Assert.NotNull(reason);
                Assert.True(reason.Contains("tracked blob hash or carriage return", StringComparison.Ordinal) ||
                    reason.Contains("attribute sources or conversions", StringComparison.Ordinal), reason);
            }
            return succeeded;
        }
    }

    private static bool Scan(WorktreeTreeDigestFixture fixture, bool reportStatus, out WorktreeChangeSetScanner.Result? result)
    {
        static string? Resolve(string root, Func<string, string?> environment) =>
            GitRefFileResolver.TryResolve(root, "HEAD^{tree}", out var tree, environment) ? tree : null;

        var succeeded = WorktreeChangeSetScanner.TryScan(fixture.Repo, fixture.ReadEnvironment, Resolve,
            id => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, id, WorktreeTreeDigest.Run),
            out result, out var deadline, reportStatus: reportStatus);
        Assert.Null(deadline);
        return succeeded;
    }

    private static void MarkStatDirty(WorktreeTreeDigestFixture fixture, string path)
    {
        var file = Path.Combine(fixture.Repo, path);
        var committedTime = File.GetLastWriteTimeUtc(file);
        File.SetLastWriteTimeUtc(file, committedTime.AddSeconds(2));
        Assert.NotEqual(committedTime, File.GetLastWriteTimeUtc(file));
    }

    private static void Write(string root, string path, string contents)
    {
        var fullPath = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, contents);
    }
}

using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class TreeBuildOutputStoreTests : IDisposable
{
    private const string Tree = "wbc1:git-tree:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherTree = "wbc1:git-tree:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string OldReceipt = """
        {"recorded_at":"2026-11-27T20:00:00+00:00","goal_id":null,"origin":"gate","tree_digest":"wbc1:git-tree:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","projects":["app.csproj"],"wall_ms":10,"cpu_ms":8,"cpu_ms_unavailable_reason":null,"cache":"none","version":1}
        """;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tree-build-output-{Guid.NewGuid():N}");
    private static readonly TreeBuildOutputIdentity Identity =
        new(["dotnet", "build", "app.csproj", "-p:A=1", "-p:A=2"], "Debug", "10.0.103", "fixture-os", "X64");

    private string StoreRoot => Path.Combine(_root, "store");
    private string Source => Path.Combine(_root, "source");
    private string Target => Path.Combine(_root, "target");

    [Fact]
    public void ForRepository_DefaultSetting_ReportsNumericBudget()
    {
        Directory.CreateDirectory(_root);
        var init = GitCli.Run(_root, "init");
        Assert.True(init.Succeeded, init.Output);

        var storage = new DotnetBuildStorageRoot(Path.Combine(_root, "build-storage"));
        var store = Assert.IsType<TreeBuildOutputStore>(TreeBuildOutputStore.ForRepository(_root, storageRoot: storage));
        var report = store.GetSizeReport();

        Assert.EndsWith("size-budget-bytes=85899345920", report, StringComparison.Ordinal);
        Assert.DoesNotContain("size-budget-bytes=none", report, StringComparison.Ordinal);
        var configured = Assert.IsType<TreeBuildOutputStore>(TreeBuildOutputStore.ForRepository(_root, 0, storage));
        Assert.EndsWith("size-budget-bytes=0", configured.GetSizeReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void Refusals_MapToDistinctReceiptReasons()
    {
        var reasons = Enum.GetValues<TreeBuildOutputRefusal>().Select(refusal => refusal.ToReceiptReason());

        Assert.Equal(new[]
        {
            "not-found", "identity-differs", "identity-incomplete", "cache-io-failure", "manifest-mismatch",
            "file-set-mismatch", "hash-mismatch", "expired", "not-attempted",
        }, reasons);
    }

    [Fact]
    public void NotAttemptedReasons_AreDistinctAndRoundTripThroughReceiptReason()
    {
        var reasons = typeof(TreeBuildOutputNotAttemptedReason).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(field => field.IsAssembly && field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!).ToArray();
        var prefix = TreeBuildOutputRefusal.NotAttempted.ToReceiptReason() + ":";

        Assert.NotEmpty(reasons);
        Assert.Equal(reasons.Length, reasons.Distinct(StringComparer.Ordinal).Count());
        Assert.All(reasons, reason =>
        {
            Assert.StartsWith(prefix, reason, StringComparison.Ordinal);
            var detail = TreeBuildOutputNotAttemptedReason.Detail(reason);
            Assert.NotEmpty(detail);
            Assert.Equal(reason, new TreeBuildOutputRestore(TreeBuildOutputRefusal.NotAttempted, Detail: detail).ReceiptReason);
        });
    }

    [Fact]
    public void TryRestore_MatchingTreeAndIdentity_CopiesEveryByteAndKeepsOtherFiles()
    {
        WriteOutputs(Source);
        WriteFile(Target, "keep.txt", [7, 9]);
        WriteFile(Target, Path.Combine("bin", "app.dll"), [42]);
        var store = new TreeBuildOutputStore(StoreRoot);
        Assert.True(store.Publish(Tree, Identity, Source));

        var result = new TreeBuildOutputStore(StoreRoot).TryRestore(Tree, Identity, Target);

        Assert.True(result.Hit);
        Assert.Equal(2, result.FileCount);
        var files = Directory.GetFiles(Source, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(Source, file)).Order().ToArray();
        Assert.Equal(files.Append("keep.txt").Order(), Directory.GetFiles(Target, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(Target, file)).Order());
        Assert.All(files, file => Assert.Equal(File.ReadAllBytes(Path.Combine(Source, file)),
            File.ReadAllBytes(Path.Combine(Target, file))));
        Assert.Equal(new byte[] { 7, 9 }, File.ReadAllBytes(Path.Combine(Target, "keep.txt")));
    }

    [Theory]
    [InlineData("tree", "not-found")]
    [InlineData("configuration", "identity-differs")]
    [InlineData("sdk", "identity-differs")]
    [InlineData("arguments", "identity-differs")]
    [InlineData("argument-order", "identity-differs")]
    [InlineData("os", "identity-differs")]
    [InlineData("architecture", "identity-differs")]
    [InlineData("altered-file", "hash-mismatch")]
    [InlineData("extra-file", "file-set-mismatch")]
    [InlineData("renamed-file", "file-set-mismatch")]
    [InlineData("unresolved", "not-found")]
    [InlineData("partial-identity", "identity-incomplete")]
    [InlineData("null-identity", "identity-incomplete")]
    [InlineData("manifest-tree", "manifest-mismatch")]
    public void TryRestore_UnmatchedOrInvalidSnapshot_RefusesWithoutTouchingTarget(string mismatch, string reason)
    {
        WriteOutputs(Source);
        var original = new byte[] { 32, 170 };
        var existing = Path.Combine("bin", "app.dll");
        WriteFile(Target, existing, original);
        var store = new TreeBuildOutputStore(StoreRoot);
        Assert.True(store.Publish(Tree, Identity, Source));
        var digest = mismatch switch { "tree" => OtherTree, "unresolved" => "unresolved", _ => Tree };
        var identity = mismatch switch
        {
            "configuration" => Identity with { Configuration = "Release" },
            "sdk" => Identity with { SdkVersion = "10.0.200" },
            "arguments" => Identity with { BuildArguments = [.. Identity.BuildArguments, "-p:B=1"] },
            "argument-order" => Identity with { BuildArguments = ["dotnet", "build", "app.csproj", "-p:A=2", "-p:A=1"] },
            "os" => Identity with { OperatingSystem = "another-os" },
            "architecture" => Identity with { Architecture = "Arm64" },
            "partial-identity" => Identity with { SdkVersion = "" },
            "null-identity" => null,
            _ => Identity
        };
        if (mismatch == "altered-file")
        {
            var cached = Assert.Single(Directory.GetFiles(StoreRoot, "app.pdb", SearchOption.AllDirectories));
            File.WriteAllBytes(cached, [25]);
        }
        if (mismatch == "extra-file")
        {
            var cached = Assert.Single(Directory.GetFiles(StoreRoot, "app.pdb", SearchOption.AllDirectories));
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(cached)!, "extra.txt"), [25]);
        }
        if (mismatch == "renamed-file")
        {
            var cached = Assert.Single(Directory.GetFiles(StoreRoot, "app.pdb", SearchOption.AllDirectories));
            File.Move(cached, Path.Combine(Path.GetDirectoryName(cached)!, "renamed.pdb"));
        }
        if (mismatch == "manifest-tree")
        {
            var manifestPath = Assert.Single(Directory.GetFiles(StoreRoot, "manifest.json", SearchOption.AllDirectories));
            var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
            Assert.Equal(Tree, manifest["tree_digest"]!.GetValue<string>());
            manifest["tree_digest"] = OtherTree;
            File.WriteAllText(manifestPath, manifest.ToJsonString());
        }

        var result = store.TryRestore(digest, identity, Target);

        Assert.False(result.Hit);
        Assert.Equal(reason, result.ReceiptReason);
        Assert.Equal(Path.Combine(Target, existing), Assert.Single(Directory.GetFiles(Target, "*", SearchOption.AllDirectories)));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(Target, existing)));
    }

    [Fact]
    public void TryRestore_CorruptManifest_RecordsJsonException()
    {
        WriteOutputs(Source);
        var store = new TreeBuildOutputStore(StoreRoot);
        Assert.True(store.Publish(Tree, Identity, Source));
        var manifest = Assert.Single(Directory.GetFiles(StoreRoot, "manifest.json", SearchOption.AllDirectories));
        File.WriteAllText(manifest, "{");

        var result = store.TryRestore(Tree, Identity, Target);

        Assert.Equal(TreeBuildOutputRefusal.CacheIoFailure, result.Refusal);
        Assert.Equal($"cache-io-failure:{nameof(JsonException)}", result.ReceiptReason);
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void TryRestore_UnreadableOutput_RecordsIOException()
    {
        WriteOutputs(Source);
        Assert.True(new TreeBuildOutputStore(StoreRoot).Publish(Tree, Identity, Source));
        var store = new TreeBuildOutputStore(StoreRoot,
            contentHash: _ => throw new IOException("The test snapshot output is unreadable."));

        var result = store.TryRestore(Tree, Identity, Target);

        Assert.Equal(TreeBuildOutputRefusal.CacheIoFailure, result.Refusal);
        Assert.Equal($"cache-io-failure:{nameof(IOException)}", result.ReceiptReason);
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void UnresolvedTree_SkipsStoreAccessOnPublishAndRestore()
    {
        WriteOutputs(Source);
        var store = new TreeBuildOutputStore(StoreRoot, contentHash: _ => throw new InvalidOperationException("Store accessed"));

        Assert.False(store.Publish("unresolved", Identity, Source));
        Assert.False(Directory.Exists(StoreRoot));
        Assert.Equal(TreeBuildOutputRefusal.NotFound, store.TryRestore("unresolved", Identity, Target).Refusal);
        Assert.False(Directory.Exists(StoreRoot));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void Publish_DifferentIdentitiesForSameTree_RetainsBothSnapshots()
    {
        WriteOutputs(Source);
        var store = new TreeBuildOutputStore(StoreRoot);
        var release = Identity with { Configuration = "Release" };
        Assert.True(store.Publish(Tree, Identity, Source));
        var file = Path.Combine("bin", "app.dll");
        WriteFile(Source, file, [23]);
        Assert.True(store.Publish(Tree, release, Source));

        Assert.True(store.TryRestore(Tree, Identity, Target).Hit);
        Assert.Equal(new byte[] { 0, 81, 255 }, File.ReadAllBytes(Path.Combine(Target, file)));
        Assert.True(store.TryRestore(Tree, release, Target).Hit);
        Assert.Equal(new byte[] { 23 }, File.ReadAllBytes(Path.Combine(Target, file)));
    }

    [Fact]
    public void Publish_ArtifactOwnershipAndWorkerDiagnostics_LeavesThemBehind()
    {
        WriteOutputs(Source);
        WriteFile(Source, DotnetBuildEnvironmentManager.ArtifactsOwnerFileName, [42]);
        WriteFile(Source, AcceptanceAttemptArtifactCustody.MarkerFileName, [42]);
        WriteFile(Source, Path.Combine("tmp", "compiler.scratch"), [42]);
        WriteFile(Source, Path.Combine("worker-host-builds", "compiler.log"), [42]);
        var store = new TreeBuildOutputStore(StoreRoot);
        Assert.True(store.Publish(Tree, Identity, Source));

        var result = store.TryRestore(Tree, Identity, Target);

        Assert.True(result.Hit);
        Assert.Equal(2, result.FileCount);
        Assert.Equal(new[] { "bin" }, Directory.GetFileSystemEntries(Target).Select(Path.GetFileName));
    }

    [Fact]
    public void TryRestore_ExpiredSnapshot_EvictsIt()
    {
        WriteOutputs(Source);
        var clock = new CacheClock();
        var store = new TreeBuildOutputStore(StoreRoot, clock);
        Assert.True(store.Publish(Tree, Identity, Source));
        Assert.Single(Directory.GetFiles(StoreRoot, "manifest.json", SearchOption.AllDirectories));
        clock.Now = clock.Now.AddDays(8);

        Assert.Equal(TreeBuildOutputRefusal.Expired, store.TryRestore(Tree, Identity, Target).Refusal);
        Assert.Empty(Directory.GetFiles(StoreRoot, "manifest.json", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void TryRestore_ExpiredIdentityWithFreshSibling_RecordsExpiredAndEvictsIt()
    {
        WriteOutputs(Source);
        var clock = new CacheClock();
        var store = new TreeBuildOutputStore(StoreRoot, clock);
        var release = Identity with { Configuration = "Release" };
        Assert.True(store.Publish(Tree, Identity, Source));
        clock.Now = clock.Now.AddDays(6);
        Assert.True(store.Publish(Tree, release, Source));
        clock.Now = clock.Now.AddDays(2);

        var result = store.TryRestore(Tree, Identity, Target);

        Assert.Equal("expired", result.ReceiptReason);
        Assert.False(Directory.Exists(Path.Combine(TreeDirectory(Tree), TreeBuildOutputStore.IdentityKey(Identity))));
        Assert.False(Directory.Exists(Target));
        Assert.True(store.TryRestore(Tree, release, Target).Hit);
    }

    [Fact]
    public void SizeBudget_PublishOverBudget_EvictsLeastRecentlyUsedUntilUnderBudget()
    {
        var clock = new CacheClock();
        var entryBytes = SeedEntry(clock);
        var budget = 2 * entryBytes + entryBytes / 2;
        var unbounded = new TreeBuildOutputStore(StoreRoot, clock);
        foreach (var digest in new[] { OtherTree, Digest('c'), Digest('d') })
        {
            clock.Now = clock.Now.AddMinutes(1);
            Assert.True(unbounded.Publish(digest, Identity, Source));
        }
        Assert.Equal(4 * entryBytes, StoredFileBytes());
        var store = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(store.Publish(Digest('e'), Identity, Source));

        Assert.Equal(2 * entryBytes, StoredFileBytes());
        Assert.Equal(TreeBuildOutputRefusal.NotFound, store.TryRestore(Tree, Identity, Target).Refusal);
        Assert.Equal(TreeBuildOutputRefusal.NotFound, store.TryRestore(OtherTree, Identity, Target).Refusal);
        Assert.Equal(TreeBuildOutputRefusal.NotFound, store.TryRestore(Digest('c'), Identity, Target).Refusal);
        Assert.True(store.TryRestore(Digest('e'), Identity, Target).Hit);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(0, 1)]
    public void SizeBudget_ResolvedFromSetting_NextPublishFitsBudgetExceptProtectedNewest(
        int budgetEntries, int retainedEntries)
    {
        var clock = new CacheClock();
        var entryBytes = SeedEntry(clock);
        var unbounded = new TreeBuildOutputStore(StoreRoot, clock);
        foreach (var digest in new[] { OtherTree, Digest('c'), Digest('d') })
        {
            clock.Now = clock.Now.AddMinutes(1);
            Assert.True(unbounded.Publish(digest, Identity, Source));
        }
        Assert.Equal(4 * entryBytes, StoredFileBytes());

        var budget = TreeBuildOutputStoreBudget.Resolve(budgetEntries * entryBytes);
        var store = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        var newest = Digest('e');
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(store.Publish(newest, Identity, Source));

        Assert.Equal(retainedEntries * entryBytes, StoredFileBytes());
        Assert.True(store.TryRestore(newest, Identity, Target).Hit);
    }

    [Fact]
    public void SizeBudget_RestoredEntrySurvivesNextPublish()
    {
        var clock = new CacheClock();
        var budget = 2 * SeedEntry(clock);
        var store = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(store.Publish(OtherTree, Identity, Source));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(store.TryRestore(Tree, Identity, Target).Hit);
        clock.Now = clock.Now.AddMinutes(1);
        var reopened = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        Assert.True(reopened.Publish(Digest('c'), Identity, Source));

        Assert.Equal(budget, StoredFileBytes());
        Assert.Equal(TreeBuildOutputRefusal.NotFound, reopened.TryRestore(OtherTree, Identity, Target).Refusal);
        Assert.True(reopened.TryRestore(Tree, Identity, Target).Hit);
    }

    [Fact]
    public void Restore_TargetValidationFailureRollsBackInstalledBytes()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "replace.dll"), "cached");
        File.WriteAllText(Path.Combine(Source, "new.dll"), "cached");
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "replace.dll"), "original");
        var store = new TreeBuildOutputStore(StoreRoot);
        Assert.True(store.Publish(Tree, Identity, Source));

        var restore = store.TryRestore(Tree, Identity, Target, validateTarget: () =>
        {
            Assert.Equal("cached", File.ReadAllText(Path.Combine(Target, "replace.dll")));
            throw new IOException("Candidate changed during installation.");
        });

        Assert.Equal(TreeBuildOutputRefusal.CacheIoFailure, restore.Refusal);
        Assert.Equal("original", File.ReadAllText(Path.Combine(Target, "replace.dll")));
        Assert.False(File.Exists(Path.Combine(Target, "new.dll")));
    }

    [Fact]
    public void Publish_ValidationFailurePreservesThePreviousSnapshot()
    {
        Directory.CreateDirectory(Source);
        var source = Path.Combine(Source, "original.dll");
        File.WriteAllText(source, "cached");
        var store = new TreeBuildOutputStore(StoreRoot);
        Assert.True(store.Publish(Tree, Identity, Source));
        File.WriteAllText(source, "replacement");

        Assert.False(store.Publish(Tree, Identity, Source, validatePublication: () =>
            throw new IOException("Candidate changed during publication.")));

        Assert.True(store.TryRestore(Tree, Identity, Target).Hit);
        Assert.Equal("cached", File.ReadAllText(Path.Combine(Target, "original.dll")));
    }

    [Fact]
    public void SizeBudget_RestoreProtectsActiveEntryAndHoldsStoreLock()
    {
        var clock = new CacheClock();
        var budget = 2 * SeedEntry(clock);
        var unbounded = new TreeBuildOutputStore(StoreRoot, clock);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(unbounded.Publish(OtherTree, Identity, Source));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(unbounded.Publish(Digest('c'), Identity, Source));
        Assert.True(StoredFileBytes() > budget);

        var store = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        var peer = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        // Keep the refreshed timestamp oldest so recency alone cannot protect this entry.
        clock.Now = clock.Now.AddMinutes(-2);
        var callbackRan = false;
        var restored = store.TryRestore(Tree, Identity, Target, prepareStagedTarget: _ =>
        {
            callbackRan = true;
            Assert.True(Directory.Exists(TreeDirectory(Tree)));
            Assert.False(peer.Publish(Digest('d'), Identity, Source));
        });

        Assert.True(callbackRan);
        Assert.True(restored.Hit);
        Assert.Equal(budget, StoredFileBytes());
        Assert.Equal(TreeBuildOutputRefusal.NotFound, store.TryRestore(OtherTree, Identity, Target).Refusal);
        Assert.True(store.TryRestore(Tree, Identity, Target).Hit);
        Assert.True(peer.Publish(Digest('d'), Identity, Source));
    }

    [Fact]
    public void SizeBudget_PublishProtectsActiveEntryWhenClockMovesBackward()
    {
        var clock = new CacheClock();
        var budget = SeedEntry(clock);
        var store = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        clock.Now = clock.Now.AddMinutes(-1);
        Assert.True(store.Publish(OtherTree, Identity, Source));

        Assert.Equal(budget, StoredFileBytes());
        Assert.Equal(TreeBuildOutputRefusal.NotFound, store.TryRestore(Tree, Identity, Target).Refusal);
        Assert.True(store.TryRestore(OtherTree, Identity, Target).Hit);
    }

    [Fact]
    public void SizeBudget_EvictedSoleTreeEntry_ReportsNotFoundThenRepublishHits()
    {
        var clock = new CacheClock();
        var budget = SeedEntry(clock);
        var store = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: budget);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(store.Publish(OtherTree, Identity, Source));

        Assert.False(Directory.Exists(TreeDirectory(Tree)));
        Assert.Equal(TreeBuildOutputRefusal.NotFound, store.TryRestore(Tree, Identity, Target).Refusal);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(store.Publish(Tree, Identity, Source));
        Assert.True(store.TryRestore(Tree, Identity, Target).Hit);
    }

    [Fact]
    public void SizeBudget_ZeroRetainsOversizedActiveEntryUntilAnotherOperation()
    {
        var clock = new CacheClock();
        SeedEntry(clock);
        var unbounded = new TreeBuildOutputStore(StoreRoot, clock);
        Assert.True(unbounded.Publish(OtherTree, Identity, Source));
        var store = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: 0);

        Assert.True(store.TryRestore(Tree, Identity, Target).Hit);
        Assert.False(Directory.Exists(TreeDirectory(OtherTree)));
        Assert.True(store.Publish(Digest('c'), Identity, Source));
        Assert.False(Directory.Exists(TreeDirectory(Tree)));
        Assert.True(store.TryRestore(Digest('c'), Identity, Target).Hit);
    }

    [Fact]
    public void GetSizeReport_ReportsExactStoredBytesAndBudget()
    {
        var clock = new CacheClock();
        var unbounded = new TreeBuildOutputStore(StoreRoot, clock);
        Assert.Throws<ArgumentOutOfRangeException>("maxBytes",
            () => new TreeBuildOutputStore(StoreRoot, clock, maxBytes: -1));
        Assert.Equal("stored-bytes=0 size-budget-bytes=none", unbounded.GetSizeReport());
        Assert.False(Directory.Exists(StoreRoot));

        SeedEntry(clock);
        Assert.True(unbounded.Publish(OtherTree, Identity, Source));
        var expectedBytes = StoredFileBytes();
        var entry = Assert.Single(Directory.GetDirectories(TreeDirectory(Tree)));
        var publishedAt = Directory.GetLastWriteTimeUtc(entry);
        clock.Now = clock.Now.AddMinutes(1);
        File.WriteAllBytes(Path.Combine(StoreRoot, ".lock"), [11, 12]);
        WriteFile(StoreRoot, Path.Combine("_staging", "partial"), [13, 14, 15]);
        var budgeted = new TreeBuildOutputStore(StoreRoot, clock, maxBytes: 1);

        Assert.Equal($"stored-bytes={expectedBytes} size-budget-bytes=1", budgeted.GetSizeReport());
        Assert.Equal($"stored-bytes={expectedBytes} size-budget-bytes=none", unbounded.GetSizeReport());
        Assert.Equal(expectedBytes, StoredFileBytes());
        Assert.Equal(publishedAt, Directory.GetLastWriteTimeUtc(entry));
    }

    [Fact]
    public void NoBudget_NeverEvictsBySize()
    {
        var clock = new CacheClock();
        var entryBytes = SeedEntry(clock);
        var store = new TreeBuildOutputStore(StoreRoot, clock);
        var digests = new[] { Tree, OtherTree, Digest('c'), Digest('d') };
        foreach (var digest in digests.Skip(1))
        {
            clock.Now = clock.Now.AddMinutes(1);
            Assert.True(store.Publish(digest, Identity, Source));
        }

        Assert.Equal(digests.Length * entryBytes, StoredFileBytes());
        foreach (var digest in digests)
            Assert.True(store.TryRestore(digest, Identity, Target).Hit);
    }

    [Fact]
    public async Task TryRestoreAsync_DifferentLiveTree_RecordsNotAttempted()
    {
        var reuse = new TreeBuildOutputReuse(
            () => throw new InvalidOperationException("Store resolution should follow the live tree check."),
            (_, _) => Task.FromResult<TreeBuildOutputIdentity?>(Identity),
            matchesLiveTree: _ => false);

        await AssertRestoreNotAttemptedAsync(reuse, TreeBuildOutputNotAttemptedReason.LiveTreeMismatch);
    }

    [Fact]
    public async Task TryRestoreAsync_UnresolvedStore_RecordsNotAttempted()
    {
        var reuse = new TreeBuildOutputReuse(() => null,
            (_, _) => throw new InvalidOperationException("Identity resolution requires a store."));

        await AssertRestoreNotAttemptedAsync(reuse, TreeBuildOutputNotAttemptedReason.NoStore);
    }

    [Fact]
    public async Task TryRestoreAsync_IncompleteIdentity_RecordsNotAttempted()
    {
        var reuse = new TreeBuildOutputReuse(
            (_, _) => Task.FromResult(TreeBuildOutputIdentityResolution.Resolved(Identity with { SdkVersion = "" })),
            () => new TreeBuildOutputStore(StoreRoot));

        await AssertRestoreNotAttemptedAsync(reuse, TreeBuildOutputNotAttemptedReason.IdentityIncomplete);
    }

    [Fact]
    public async Task TryRestoreAsync_LegacyIdentityResolverReturnsNull_RecordsUnresolved()
    {
        var reuse = new TreeBuildOutputReuse(new TreeBuildOutputStore(StoreRoot),
            (_, _) => Task.FromResult<TreeBuildOutputIdentity?>(null));

        await AssertRestoreNotAttemptedAsync(reuse, TreeBuildOutputNotAttemptedReason.IdentityUnresolved);
    }

    [Fact]
    public async Task TryRestoreAsync_IdentityResolutionFails_RecordsNotAttemptedWithExceptionType()
    {
        var reuse = new TreeBuildOutputReuse(new TreeBuildOutputStore(StoreRoot),
            (_, _) => Task.FromException<TreeBuildOutputIdentity?>(new IOException("Identity resolution failed.")));

        await AssertRestoreNotAttemptedAsync(reuse, $"{TreeBuildOutputRefusal.NotAttempted.ToReceiptReason()}:{nameof(IOException)}");
    }

    private async Task AssertRestoreNotAttemptedAsync(TreeBuildOutputReuse reuse, string reason)
    {
        var phase = new DotnetTestBuildPhase(Identity.BuildArguments, null)
        {
            BuildEnvironment = new DotnetBuildEnvironment("lease", _root, Target,
                Path.Combine(_root, "lock"), ["--artifacts-path", Target], "owner"),
        };
        var site = new BuildReceiptSite(_root, "goal", "gate", Tree, Reuse: reuse);

        Assert.Null(await TreeBuildOutputReuse.TryRestoreAsync(phase, site));

        Assert.Equal(TreeBuildOutputRefusal.NotAttempted, phase.TreeOutputRestore?.Refusal);
        Assert.Equal(("miss", reason), BuildReceiptSiteCacheStatus.Resolve(phase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureAsync_SameTreeAcrossBuildOrigins_SkipsManagedBuildAndRecordsHit(bool coldBaseCache)
    {
        var store = new TreeBuildOutputStore(StoreRoot);
        var reuse = new TreeBuildOutputReuse(store, (_, _) => Task.FromResult<TreeBuildOutputIdentity?>(Identity));
        var invocations = new List<string>();
        var receipts = new List<string>();
        var ledger = new BuildReceiptLedger((_, line) => receipts.Add(line));
        var baseCache = new DotnetBaseBuildCache(Path.Combine(_root, "base-cache"));
        var basePlan = coldBaseCache
            ? new DotnetBaseBuildCachePlan(new string('c', 40), ["app.csproj"], [], ["app.csproj"])
            : null;

        var first = await Run(Tree, "pre-review-evidence", Source, basePlan);
        Assert.True(first.Run.Result.Passed);
        if (coldBaseCache)
            Assert.Contains("projects=app.csproj=miss", first.Run.Result.ResultSummary, StringComparison.Ordinal);
        Assert.Equal(new[] { Source }, invocations);
        var second = await Run(Tree, "gate", Target, basePlan);
        Assert.True(second.Run.Result.Passed);
        Assert.True(second.ContributesToCheck);
        Assert.StartsWith("tree-output-reuse status=hit", second.Run.Result.ResultSummary);
        Assert.Equal(new[] { Source }, invocations);
        var output = Path.Combine("bin", "app.dll");
        Assert.Equal(File.ReadAllBytes(Path.Combine(Source, output)), File.ReadAllBytes(Path.Combine(Target, output)));
        var thirdPath = Path.Combine(_root, "third");
        var third = await Run(OtherTree, "gate", thirdPath);
        Assert.True(third.Run.Result.Passed);
        Assert.Equal(new[] { Source, thirdPath }, invocations);

        Assert.Collection(receipts.Select(Parse),
            receipt =>
            {
                Assert.Equal("pre-review-evidence", receipt.Origin);
                Assert.Equal(Tree, receipt.TreeDigest);
                Assert.Equal("miss", receipt.Cache);
                Assert.Equal("not-found", receipt.RefusalReason);
            },
            receipt =>
            {
                Assert.Equal("gate", receipt.Origin);
                Assert.Equal(Tree, receipt.TreeDigest);
                Assert.Equal("hit", receipt.Cache);
                Assert.Null(receipt.RefusalReason);
                Assert.Equal(0d, receipt.CpuMs);
            },
            receipt =>
            {
                Assert.Equal(OtherTree, receipt.TreeDigest);
                Assert.Equal("miss", receipt.Cache);
                Assert.Equal("not-found", receipt.RefusalReason);
            });

        Task<DotnetTestBuildPhaseResult> Run(string digest, string origin, string artifacts,
            DotnetBaseBuildCachePlan? plan = null)
        {
            var phase = new DotnetTestBuildPhase(Identity.BuildArguments, plan);
            var environment = new DotnetBuildEnvironment("lease", _root, artifacts,
                Path.Combine(_root, "lock"), ["--artifacts-path", artifacts], "owner");
            var hooks = new AcceptanceDotnetBuildPhaseHooks(
                (arguments, _, prepare, owned) =>
                {
                    Assert.Equal(Identity.BuildArguments, arguments);
                    Assert.Null(prepare);
                    Assert.Same(environment, owned);
                    invocations.Add(artifacts);
                    WriteOutputs(artifacts);
                    return Task.FromResult((new AcceptanceCheckResult("build", true, 0, null, artifacts), false));
                },
                _ => environment, value => value, () => baseCache,
                (_, _) => Task.FromResult<DotnetBaseBuildCacheIdentity?>(new("fixture-base")),
                ReceiptSite: new BuildReceiptSite(_root, "goal", origin, digest, ledger, reuse));
            return AcceptanceDotnetBuildPhase.EnsureAsync(phase, origin, hooks);
        }
    }

    [Fact]
    public void ReceiptAndReport_OldLinesParseAndHitsAreExcludedFromRepeatedTrees()
    {
        var old = Parse(OldReceipt);
        Assert.Null(old.RefusalReason);
        var miss = old with { Cache = "miss", RefusalReason = "identity-differs" };
        var serialized = miss.ToJson();
        Assert.Contains("\"refusal_reason\":\"identity-differs\"", serialized, StringComparison.Ordinal);
        Assert.Equal("identity-differs", Parse(serialized).RefusalReason);
        var hit = old with { Origin = "pre-review-evidence", Cache = "hit", CpuMs = 0 };

        var report = new BuildReceiptReport([serialized, hit.ToJson()]);

        Assert.Equal(0, report.Skipped);
        Assert.Equal(1, Assert.Single(report.Origins, origin => origin.Origin == "pre-review-evidence").CacheHits);
        Assert.Empty(report.Repeats);
    }

    [Fact]
    public async Task DifferentWorktrees_RecordCrossOriginHitAndRejectStaleOrDamagedOutputs()
    {
        var producer = CreatePortableProject("producer");
        var consumer = CreatePortableProject("consumer");
        var store = new TreeBuildOutputStore(StoreRoot);
        var receipts = new List<string>();
        var ledger = new BuildReceiptLedger((_, line) => receipts.Add(line));

        await Run(producer, Source, "pre-review-evidence", Tree);
        await Run(consumer, Target, "worker-check", Tree);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Source, "bin", "app.dll")),
            File.ReadAllBytes(Path.Combine(Target, "bin", "app.dll")));
        await Run(consumer, Target, "gate", OtherTree);
        File.WriteAllText(Assert.Single(Directory.GetFiles(TreeDirectory(Tree), "app.dll", SearchOption.AllDirectories)), "damaged");
        await Run(consumer, Target, "train", Tree);

        Assert.Equal(new[]
        {
            ("pre-review-evidence", "miss", (string?)"not-found"),
            ("worker-check", "hit", null),
            ("gate", "miss", "not-found"),
            ("train", "miss", "hash-mismatch")
        }, receipts.Select(Parse).Select(row => (row.Origin, row.Cache, row.RefusalReason)));

        async Task Run(string root, string outputs, string origin, string tree)
        {
            string[] arguments = ["dotnet", "build", Path.Combine(root, "Probe.csproj")];
            var phase = new DotnetTestBuildPhase(arguments, null);
            var environment = OutputEnvironment(root, outputs);
            var reuse = new TreeBuildOutputReuse(store, (build, lease) => ResolveProbe(root, build.BuildArguments, lease));
            var hooks = new AcceptanceDotnetBuildPhaseHooks(
                (_, _, _, _) =>
                {
                    Assert.NotEqual("worker-check", origin);
                    WriteOutputs(outputs);
                    return Task.FromResult((new AcceptanceCheckResult("build", true, 0, null, outputs), false));
                },
                _ => environment, value => value, () => throw new InvalidOperationException("Unexpected base cache."),
                (_, _) => Task.FromResult<DotnetBaseBuildCacheIdentity?>(null),
                ReceiptSite: new BuildReceiptSite(root, "goal", origin, tree, ledger, reuse));
            var result = await AcceptanceDotnetBuildPhase.EnsureAsync(phase, origin, hooks);
            Assert.True(result.Run.Result.Passed);
        }
    }

    private static DotnetBuildEnvironment OutputEnvironment(string root, string outputs) =>
        new("lease", root, outputs, Path.Combine(root, "lock"), ["--artifacts-path", outputs], "owner");

    private static Task<TreeBuildOutputIdentity?> ResolveProbe(string root, string[] arguments, DotnetBuildEnvironment environment) =>
        TreeBuildOutputIdentityResolver.ResolveAsync(arguments, environment, root, null, CancellationToken.None,
            (_, _) => Task.FromResult<string?>("""{"Properties":{"Configuration":"Debug","NETCoreSdkVersion":"10.0.100"}}"""));

    [Fact]
    public async Task RestoredAssemblyReadsConsumerSentinelAndEmbedsOnlyMappedSource()
    {
        var producer = CreatePortableProject("producer");
        var consumer = CreatePortableProject("consumer");
        var output = Path.Combine(_root, "producer-output");
        var second = Path.Combine(_root, "consumer-output");
        var roots = new[] { producer, consumer };

        Build(producer, output);
        Build(consumer, second);
        var store = new TreeBuildOutputStore(StoreRoot);
        var identity = await ResolveProbe(producer, ["dotnet", "build", "Probe.csproj"], OutputEnvironment(producer, output));
        Assert.NotNull(identity);
        Assert.True(store.Publish(Tree, identity, output));
        var relocated = await ResolveProbe(consumer, ["dotnet", "build", "Probe.csproj"], OutputEnvironment(consumer, Target));
        Assert.True(store.TryRestore(Tree, relocated, Target).Hit);

        var restored = Path.Combine(Target, "Probe.dll");
        Assert.Equal(File.ReadAllBytes(Path.Combine(output, "Probe.dll")), File.ReadAllBytes(restored));
        Assert.Equal("consumer", RunProbe(consumer, consumer, restored));
        Assert.Equal("producer", RunProbe(consumer, producer, restored));
        Assert.Equal(VerifiedRepositoryRoot.VariableName, RunProbe(consumer, null, restored));

        void Build(string root, string destination)
        {
            var result = RunDotnet(root, root, "build", "Probe.csproj", "--output", destination,
                "--disable-build-servers", "-p:UseAppHost=false", "-v:q");
            Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
            foreach (var file in new[] { "Probe.dll", "Probe.pdb" })
            {
                var bytes = File.ReadAllBytes(Path.Combine(destination, file));
                foreach (var path in roots.SelectMany(path => new[] { path, path.Replace('\\', '/') }))
                {
                    Assert.True(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(path)) < 0, file);
                    Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(path)) < 0, file);
                }
            }
            Assert.Equal("/_/Program.cs",
                RunProbe(root, root, Path.Combine(destination, "Probe.dll"), "source").Replace('\\', '/'));
        }
    }

    private string CreatePortableProject(string name)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        var repository = VerifiedRepositoryRoot.Find();
        Directory.CreateDirectory(Path.Combine(root, "tests"));
        // Receipt custody requires a common Git directory with both stores present.
        Directory.CreateDirectory(Path.Combine(root, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(root, ".git", "refs"));
        File.WriteAllText(Path.Combine(root, "Mcg.AgentOrchestrator.sln"), "");
        File.WriteAllText(Path.Combine(root, "sentinel.txt"), name);
        File.Copy(Path.Combine(repository, "Directory.Build.props"), Path.Combine(root, "Directory.Build.props"));
        File.Copy(Path.Combine(repository, "tests", "Mcg.AgentOrchestrator.TestSupport", "VerifiedRepositoryRoot.cs"),
            Path.Combine(root, "VerifiedRepositoryRoot.cs"));
        File.WriteAllText(Path.Combine(root, "Probe.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <NuGetAudit>false</NuGetAudit>
                <DebugType>portable</DebugType>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "Program.cs"), """
            static string Source([System.Runtime.CompilerServices.CallerFilePath] string file = "") => file;
            if (args.Length > 0)
                Console.Write(Source());
            else
            {
                try { Console.Write(File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "sentinel.txt"))); }
                catch (DirectoryNotFoundException error) when (error.Message.Contains(VerifiedRepositoryRoot.VariableName, StringComparison.Ordinal))
                {
                    Console.Write(VerifiedRepositoryRoot.VariableName);
                }
            }
            """);
        return root;
    }

    private string RunProbe(string root, string? selected, string assembly, params string[] arguments)
    {
        var result = RunDotnet(root, selected, [assembly, .. arguments]);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        return result.Stdout.Trim();
    }

    private TestChildProcessCapture.Result RunDotnet(string root, string? selected, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var environment = start.Environment.ToDictionary(pair => pair.Key, pair => pair.Value);
        var environmentRoot = Path.Combine(_root, "environment");
        GoalAcceptanceVerifier.ConfigureHermeticVerificationEnvironment(environment, root, environmentRoot);
        var profile = Directory.CreateDirectory(Path.Combine(environmentRoot, "profile")).FullName;
        environment["HOME"] = profile;
        environment["USERPROFILE"] = profile;
        DotnetChildProfileEnvironment.Apply(environment);
        environment["NUGET_PACKAGES"] = Path.Combine(environmentRoot, "packages");
        environment["TEMP"] = environment["TMP"] = Directory.CreateDirectory(Path.Combine(environmentRoot, "temp")).FullName;
        start.Environment.Clear();
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        if (selected is null)
            start.Environment.Remove(VerifiedRepositoryRoot.VariableName);
        else
            start.Environment[VerifiedRepositoryRoot.VariableName] = selected;
        return TestChildProcessCapture.Run(start, hangBound: TimeSpan.FromMinutes(3));
    }

    private static BuildReceipt Parse(string line)
    {
        Assert.True(BuildReceipt.TryParse(line, out var receipt));
        return Assert.IsType<BuildReceipt>(receipt);
    }

    private static string Digest(char digit) => $"wbc1:git-tree:{new string(digit, 40)}";

    private string TreeDirectory(string digest) => Path.Combine(StoreRoot, TreeBuildOutputStore.HashKey(digest));

    private long SeedEntry(CacheClock clock)
    {
        WriteOutputs(Source);
        var store = new TreeBuildOutputStore(StoreRoot, clock);
        Assert.True(store.Publish(Tree, Identity, Source));
        return StoredFileBytes();
    }

    private long StoredFileBytes() => Directory.EnumerateDirectories(StoreRoot)
        .Where(path => Path.GetFileName(path) is { Length: 64 } name && name.All(Uri.IsHexDigit))
        .SelectMany(path => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        .Sum(path => new FileInfo(path).Length);

    private static void WriteOutputs(string directory)
    {
        WriteFile(directory, Path.Combine("bin", "app.dll"), [0, 81, 255]);
        WriteFile(directory, Path.Combine("bin", "symbols", "app.pdb"), [70, 71]);
    }

    private static void WriteFile(string directory, string relativePath, byte[] content)
    {
        var path = Path.Combine(directory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class CacheClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

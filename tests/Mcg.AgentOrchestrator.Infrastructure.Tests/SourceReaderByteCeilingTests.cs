using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

// Parallel-safe: every test owns its cache directories and in-memory source trees.
public sealed class SourceReaderByteCeilingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Encode_PicksSmallerFormAndRoundTripsAtDecodeCeiling(bool compressible)
    {
        var json = compressible ? JsonSerializer.SerializeToUtf8Bytes(new string('a', 20_000)) : "{}"u8.ToArray();
        var stored = SourceReaderStoredPayload.Encode(json);

        Assert.Equal(compressible ? SourceReaderStoredPayload.BrotliMarker : SourceReaderStoredPayload.PlainMarker,
            stored[0]);
        if (compressible) Assert.True(stored.Length < json.Length + 1);
        else Assert.Equal(json.Length + 1, stored.Length);
        Assert.Equal(json, SourceReaderStoredPayload.Decode(stored, json.Length));
        Assert.Null(SourceReaderStoredPayload.Decode(stored, json.Length - 1));
    }

    [Fact]
    public void Decode_RejectsUnknownMarkerAndIncompleteOrInvalidFrames()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new string('a', 128));
        var valid = SourceReaderStoredPayload.Encode(json);
        Assert.Equal(SourceReaderStoredPayload.BrotliMarker, valid[0]);
        Assert.Equal(json, SourceReaderStoredPayload.Decode(valid, json.Length));

        Assert.Null(SourceReaderStoredPayload.Decode([], json.Length));
        Assert.Null(SourceReaderStoredPayload.Decode([0xff, ..valid[1..]], json.Length));
        Assert.Null(SourceReaderStoredPayload.Decode([SourceReaderStoredPayload.PlainMarker], json.Length));
        Assert.Null(SourceReaderStoredPayload.Decode(valid.AsSpan(0, valid.Length - 1), json.Length));
        // The Brotli window bits 0x11 are reserved in the standard stream format.
        Assert.Null(SourceReaderStoredPayload.Decode([SourceReaderStoredPayload.BrotliMarker, 0x11], json.Length));
        Assert.Null(SourceReaderStoredPayload.Decode([..valid, 0x00], json.Length));
    }

    [Fact]
    public void StoredForm_MeasuresExactEntryAndRecordBytesOnFixedTree()
    {
        using var storage = new Storage();
        var sources = ScanTree(0, scanCount: 16);
        var cache = new SourceReaderAnalysisCache(storage.Path);
        var analysis = Analyze(cache, sources);
        Assert.Equal(16, analysis.AssemblyScans.Count);
        var entry = Assert.Single(GenerationFiles(storage.Path));
        var records = GenerationFiles(storage.Path, "records");
        Assert.Equal(sources.Trees.Count, records.Length);

        var entryPlainBytes = ReadStoredJson(entry.FullName).LongLength;
        var entryStoredBytes = entry.Length;
        var recordsPlainBytes = records.Sum(record => ReadStoredJson(record.FullName).LongLength);
        var recordsStoredBytes = records.Sum(record => record.Length);
        var sizes = $"Exact entry plain {entryPlainBytes} bytes, stored {entryStoredBytes} bytes. " +
            $"Facts records plain {recordsPlainBytes} bytes, stored {recordsStoredBytes} bytes.";

        Assert.True(entryStoredBytes <= entryPlainBytes, sizes);
        Assert.True(recordsStoredBytes < recordsPlainBytes, sizes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OversizedExactHitEntry_IsNotPublishedAndLeavesGenerationsUntouched(bool useStoredBoundary)
    {
        using var storage = new Storage();
        var seed = new SourceReaderAnalysisCache(storage.Path);
        for (var index = 0; index < 3; index++)
        {
            var sources = ScanTree(index);
            Analyze(seed, sources);
            SetGenerationTime(seed.EntryPath(SourceReaderAnalysisCache.Key(sources))!, index);
        }
        var entries = Directory.GetFiles(storage.Path, "*.json").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, entries.Length);
        var before = entries.Select(path => (Bytes: File.ReadAllBytes(path), Timestamp: File.GetLastWriteTimeUtc(path))).ToArray();

        var candidate = ScanTree(3, scanCount: 5);
        var entryCeiling = 1L;
        var totalCeiling = 1L;
        if (useStoredBoundary)
        {
            var calibration = new SourceReaderAnalysisCache(Path.Combine(storage.Path, "calibration"));
            Analyze(calibration, candidate);
            var path = calibration.EntryPath(SourceReaderAnalysisCache.Key(candidate))!;
            entryCeiling = ReadStoredJson(path).LongLength;
            var storedSize = new FileInfo(path).Length;
            Assert.True(storedSize < entryCeiling);
            totalCeiling = storedSize - 1;
        }
        var cache = new SourceReaderAnalysisCache(storage.Path)
            { EntryByteCeiling = entryCeiling, TotalByteCeiling = totalCeiling };
        var actual = Analyze(cache, candidate);

        Assert.Equal(1L, cache.AnalysisCount);
        AssertEquivalent(Analyze(new(null), candidate), actual);
        Assert.False(File.Exists(cache.EntryPath(SourceReaderAnalysisCache.Key(candidate))));
        Assert.Empty(Directory.GetFiles(storage.Path, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(entries, Directory.GetFiles(storage.Path, "*.json").Order(StringComparer.Ordinal).ToArray());
        foreach (var (entry, original) in entries.Zip(before))
        {
            Assert.Equal(original.Bytes, File.ReadAllBytes(entry));
            Assert.Equal(original.Timestamp, File.GetLastWriteTimeUtc(entry));
        }
    }

    [Theory]
    [InlineData("record")]
    [InlineData("inventory")]
    [InlineData("total")]
    public void OversizedFileFacts_AreNotWrittenAndNextAnalysisFullyExtracts(string oversized)
    {
        using var storage = new Storage();
        var sources = oversized == "record"
            ? Sources(Enumerable.Range(0, 2).Select(index => ($"Small{index}", $"public class Small{index} {{}}"))
                .Append(("Large", "public class Large { " +
                    string.Join(" ", Enumerable.Range(0, 64).Select(index => $"public int Member{index}() => {index};")) + " }")))
            : Sources(Enumerable.Range(0, 32).Select(index => ($"Small{index}", $"public class Small{index} {{}}")));
        var key = SourceReaderAnalysisCache.Key(sources);
        var controlPath = Path.Combine(storage.Path, "control");
        var control = new SourceReaderAnalysisCache(controlPath);
        Analyze(control, sources);
        var inventory = Assert.Single(GenerationFiles(controlPath, "publications")).Length;
        var records = GenerationFiles(controlPath, "records").Select(file => file.Length).OrderDescending().ToArray();
        Assert.Equal(sources.Trees.Count, records.Length);
        var (entryCeiling, totalCeiling) = oversized switch
        {
            "record" => (records[0] - 1, SourceReaderAnalysisCache.MaxTotalBytes),
            "inventory" => (inventory - 1, SourceReaderAnalysisCache.MaxTotalBytes),
            _ => (Math.Max(inventory, records[0]), inventory + records.Sum() - 1)
        };
        Assert.Equal(oversized == "inventory", inventory > entryCeiling);
        Assert.Equal(oversized == "record" ? 1 : 0, records.Count(bytes => bytes > entryCeiling));

        var cachePath = Path.Combine(storage.Path, "limited");
        var cache = new SourceReaderAnalysisCache(cachePath)
            { EntryByteCeiling = entryCeiling, TotalByteCeiling = totalCeiling };
        var cold = Analyze(new(null), sources);
        AssertEquivalent(cold, Analyze(cache, sources));
        Assert.True(File.Exists(cache.EntryPath(key)));
        Assert.Empty(GenerationFiles(cachePath, "publications"));
        Assert.Empty(GenerationFiles(cachePath, "records"));
        Assert.Empty(Directory.GetFiles(cachePath, "*.tmp", SearchOption.AllDirectories));

        File.Delete(control.EntryPath(key)!);
        var incremental = new SourceReaderAnalysisCache(controlPath);
        AssertEquivalent(cold, Analyze(incremental, sources));
        Assert.Equal(1L, incremental.AnalysisCount);
        Assert.Equal(0L, incremental.SemanticFileCount);

        File.Delete(cache.EntryPath(key)!);
        var retry = new SourceReaderAnalysisCache(cachePath)
            { EntryByteCeiling = entryCeiling, TotalByteCeiling = totalCeiling };
        AssertEquivalent(cold, Analyze(retry, sources));
        Assert.Equal((long)sources.Trees.Count, retry.SemanticFileCount);
        Assert.True(retry.SemanticFileCount > incremental.SemanticFileCount);
    }

    [Fact]
    public void VaryingGenerations_StayWithinTotalByteCeiling()
    {
        using var storage = new Storage();
        var trees = Enumerable.Range(0, 6).Select(index => ScanTree(index, scanCount: index + 1)).ToArray();
        var keys = trees.Select(SourceReaderAnalysisCache.Key).ToArray();
        var footprints = trees.Select((sources, index) =>
        {
            var path = Path.Combine(storage.Path, $"calibration{index}");
            var cache = new SourceReaderAnalysisCache(path);
            Analyze(cache, sources);
            return (Exact: new FileInfo(cache.EntryPath(keys[index])!).Length, Facts: FactsBytes(path));
        }).ToArray();

        // Calibrate each store independently so both byte limits bind before the count limit.
        var exactCeiling = footprints.Max(size => size.Exact);
        var factsCeiling = footprints.Max(size => size.Facts);
        var exactPath = Path.Combine(storage.Path, "exact-budget");
        var factsPath = Path.Combine(storage.Path, "facts-budget");
        var exact = new SourceReaderAnalysisCache(exactPath) { TotalByteCeiling = exactCeiling };
        var facts = new SourceReaderAnalysisCache(factsPath) { TotalByteCeiling = factsCeiling };
        var store = new SourceReaderFileFactsStore(factsPath);
        var usages = new List<(long Exact, long Facts)>();

        for (var index = 0; index < trees.Length; index++)
        {
            var key = keys[index];
            Analyze(exact, trees[index]);
            Analyze(facts, trees[index]);
            Assert.True(exact.TryRead(key, out _));
            Assert.True(File.Exists(store.PublicationPath(key)));
            SetGenerationTime(exact.EntryPath(key)!, index);
            SetGenerationTime(store.PublicationPath(key)!, index);
            usages.Add((GenerationFiles(exactPath).Sum(file => file.Length), FactsBytes(factsPath)));
            AssertRetainedSuffix(keys[..(index + 1)], exact.EntryPath);
            AssertRetainedSuffix(keys[..(index + 1)], store.PublicationPath);
        }

        var peakExact = usages.Max(size => size.Exact);
        var peakFacts = usages.Max(size => size.Facts);
        var final = usages[^1];
        Assert.True(peakExact <= exactCeiling,
            $"Exact-hit peak {peakExact} bytes, final {final.Exact} bytes, ceiling {exactCeiling} bytes.");
        Assert.True(peakFacts <= factsCeiling,
            $"File-facts peak {peakFacts} bytes, final {final.Facts} bytes, ceiling {factsCeiling} bytes.");
        Assert.True(GenerationFiles(exactPath).Length < trees.Length);
        Assert.True(GenerationFiles(factsPath, "publications").Length < trees.Length);
    }

    [Fact]
    public void AnalysisIsIdenticalOnHitAfterEvictionAndAfterColdRegeneration()
    {
        using var storage = new Storage();
        var target = ScanTree(0);
        var competing = ScanTree(1, scanCount: 2);
        var key = SourceReaderAnalysisCache.Key(target);
        var competingKey = SourceReaderAnalysisCache.Key(competing);
        var calibration = new SourceReaderAnalysisCache(Path.Combine(storage.Path, "calibration"));
        Analyze(calibration, target);
        Analyze(calibration, competing);
        var ceiling = Math.Max(new FileInfo(calibration.EntryPath(key)!).Length,
            new FileInfo(calibration.EntryPath(competingKey)!).Length);
        var cachePath = Path.Combine(storage.Path, "candidate");
        var cache = new SourceReaderAnalysisCache(cachePath) { TotalByteCeiling = ceiling };
        var expected = Analyze(new(null), target);
        Assert.True(expected.DeclaresSnapshotCache);
        Assert.Contains("FirstTests", expected.ReaderOwners);
        Assert.NotEmpty(Assert.Single(expected.AssemblyScans).CallPositions);

        AssertEquivalent(expected, Analyze(cache, target));
        Assert.NotEmpty(ReadStoredJson(cache.EntryPath(key)!));
        AssertEquivalent(expected, Analyze(cache, target));
        Assert.Equal(1L, cache.AnalysisCount);
        SetGenerationTime(cache.EntryPath(key)!, 40_000);

        Analyze(cache, competing);
        Assert.True(cache.TryRead(competingKey, out _));
        Assert.False(File.Exists(cache.EntryPath(key)));
        Assert.Equal(2L, cache.AnalysisCount);
        AssertEquivalent(expected, Analyze(cache, target));
        Assert.True(cache.TryRead(key, out _));
        Assert.Equal(3L, cache.AnalysisCount);

        Directory.Delete(cachePath, recursive: true);
        Directory.CreateDirectory(cachePath);
        Assert.Empty(Directory.EnumerateFileSystemEntries(cachePath));
        var cold = new SourceReaderAnalysisCache(cachePath) { TotalByteCeiling = ceiling };
        AssertEquivalent(expected, Analyze(cold, target));
        Assert.True(cold.TryRead(key, out _));
        Assert.Equal((long)target.Trees.Count, cold.SemanticFileCount);
    }

    [Fact]
    public void PreviousFormatEntryAndRecords_MissAndRegenerateIdenticalAnalysis()
    {
        using var storage = new Storage();
        var sources = ScanTree(0, scanCount: 3);
        var cache = new SourceReaderAnalysisCache(storage.Path);
        var expected = Analyze(cache, sources);
        var key = SourceReaderAnalysisCache.Key(sources);
        var entry = cache.EntryPath(key)!;
        var records = GenerationFiles(storage.Path, "records");
        Assert.Equal(sources.Trees.Count, records.Length);
        Assert.True(cache.TryRead(key, out _));

        var identities = sources.Trees.Select(tree => (SourceReaderFileFacts.RelativePath(sources, tree),
            SourceReaderFileFacts.Hash(tree.GetText().ToString()))).ToArray();
        var store = new SourceReaderFileFactsStore(storage.Path);
        Assert.Equal(sources.Trees.Count, Assert.IsType<SourceReaderFileFacts[]>(store.FindBaseline(identities, out _)).Length);
        foreach (var path in records.Select(record => record.FullName).Prepend(entry))
        {
            var previous = Assert.IsType<JsonObject>(JsonNode.Parse(ReadStoredJson(path)));
            previous["FormatVersion"] = 11;
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(previous));
        }

        // Keep the inventory current so the baseline lookup reaches the legacy records.
        Assert.False(cache.TryRead(key, out _));
        Assert.Null(store.FindBaseline(identities, out _));
        var fresh = new SourceReaderAnalysisCache(storage.Path);
        AssertEquivalent(expected, Analyze(fresh, sources));
        Assert.Equal(1L, fresh.AnalysisCount);
        Assert.Equal((long)sources.Trees.Count, fresh.SemanticFileCount);
        Assert.True(fresh.TryRead(key, out var regenerated));
        AssertEquivalent(expected, regenerated);
    }

    private static ImpactReplayTestSourceIndex ScanTree(int generation, int scanCount = 1) =>
        Sources(Enumerable.Range(0, scanCount).Select(index =>
            (Name: $"Scan{generation}_{index}", Text: $$"""
            public class Scan{{generation}}_{{index}} {
                public void Run() { Get(typeof(Scan{{generation}}_{{index}}).Assembly); }
                private static void Get(object assembly) {}
            }
            """))
            .Append(("Snapshot", "public static class RepositorySourceSnapshotCache { public static object Get(string root) => null; }"))
            .Append(("Reader", "public class FirstTests { public void Reads() { RepositorySourceSnapshotCache.Get(\"root\"); } }")));

    private static ImpactReplayTestSourceIndex Sources(IEnumerable<(string Name, string Text)> files) =>
        new(files.Select(file => (SyntaxTree)CSharpSyntaxTree.ParseText(file.Text, path: $"tests/{file.Name}.cs")));

    private static SourceReaderAnalysisCache.Analysis Analyze(SourceReaderAnalysisCache cache, ImpactReplayTestSourceIndex sources) =>
        cache.GetOrAnalyze(sources, SourceReadingGuardTestClasses.Extract, SourceReadingGuardTestClasses.Evaluate);

    private static void AssertEquivalent(SourceReaderAnalysisCache.Analysis expected, SourceReaderAnalysisCache.Analysis actual)
    {
        Assert.Equal(expected.DeclaresSnapshotCache, actual.DeclaresSnapshotCache);
        Assert.Equal(expected.ReaderOwners, actual.ReaderOwners);
        Assert.Equal(expected.AssemblyScans.Count, actual.AssemblyScans.Count);
        foreach (var (before, after) in expected.AssemblyScans.Zip(actual.AssemblyScans))
        {
            Assert.Equal(before.ContentHash, after.ContentHash);
            Assert.Equal(before.TextLength, after.TextLength);
            Assert.Equal(before.CallPositions, after.CallPositions);
        }
    }

    private static void SetGenerationTime(string path, int order) =>
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddDays(order));

    private static void AssertRetainedSuffix(string[] keys, Func<string, string?> path)
    {
        var present = keys.Where(key => File.Exists(path(key))).ToArray();
        Assert.Equal(keys.TakeLast(present.Length).ToArray(), present);
    }

    private static FileInfo[] GenerationFiles(string root, string? subdirectory = null)
    {
        var path = subdirectory is null ? root : Path.Combine(root, "file-facts", subdirectory);
        return Directory.Exists(path) ? new DirectoryInfo(path).GetFiles("*.json") : [];
    }

    private static long FactsBytes(string root) =>
        GenerationFiles(root, "records").Sum(file => file.Length) + GenerationFiles(root, "publications").Sum(file => file.Length);

    private static byte[] ReadStoredJson(string path) => Assert.IsType<byte[]>(
        SourceReaderStoredPayload.Decode(File.ReadAllBytes(path), SourceReaderAnalysisCache.MaxEntryBytes));

    private sealed class Storage : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("source-reader-byte-ceiling-");
        internal string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}

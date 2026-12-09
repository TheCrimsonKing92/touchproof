using System.Text.Json;
using System.Text.Json.Serialization;
using static Mcg.AgentOrchestrator.Infrastructure.SourceReaderAnalysisCache;

namespace Mcg.AgentOrchestrator.Infrastructure;

// One record per content hash, with separate facts for each path. A publication pins the facts to the tree
// that produced them, since the same source text can bind differently in another tree.
internal sealed class SourceReaderFileFactsStore(
    string? directory, long entryByteCeiling = MaxEntryBytes, long totalByteCeiling = MaxTotalBytes)
{
    internal const int RetainedPublications = RetainedGenerations;
    private readonly string? _root = directory is null ? null : Path.Combine(directory, "file-facts");

    internal string? RecordPath(string contentHash) =>
        _root is null ? null : Path.Combine(_root, "records", contentHash + ".json");

    internal string? PublicationPath(string key) =>
        _root is null ? null : Path.Combine(_root, "publications", key + ".json");

    internal SourceReaderFileFacts[]? FindBaseline(
        IReadOnlyList<(string Path, string ContentHash)> candidate,
        out Dictionary<SourceReaderFileFacts, string> loadedDigests)
    {
        loadedDigests = new(ReferenceEqualityComparer.Instance);
        if (candidate.Count == 0 || _root is null) return null;
        var hashes = new Dictionary<string, string>(candidate.Count, StringComparer.Ordinal);
        foreach (var (filePath, hash) in candidate)
            if (string.IsNullOrWhiteSpace(filePath) || !hashes.TryAdd(filePath, hash)) return null;

        try
        {
            var publications = ListPublications(new DirectoryInfo(Path.Combine(_root, "publications")))
                .Take(RetainedPublications).Select(ReadPublication).OfType<Publication>()
                .Select(publication => (publication.Entries,
                    Overlap: publication.Entries.Count(entry => hashes.GetValueOrDefault(entry.Path) == entry.ContentHash)))
                .Where(publication => publication.Overlap > 0 && (long)publication.Overlap * 2 >= candidate.Count)
                .OrderByDescending(publication => publication.Overlap);
            foreach (var publication in publications)
            {
                loadedDigests.Clear();
                foreach (var entry in publication.Entries)
                {
                    if (TryGet(entry.ContentHash, entry.Path, entry.Digest, out var facts))
                        loadedDigests.Add(facts, entry.Digest);
                    // Plan needs old facts for changed and removed files to seed invalidation.
                    // An unchanged file whose record is absent can enter Plan as an addition.
                    else if (hashes.GetValueOrDefault(entry.Path) != entry.ContentHash)
                    {
                        loadedDigests.Clear();
                        break;
                    }
                }
                var baseline = loadedDigests.Keys.ToArray();
                if (baseline.Length != 0 && SourceReaderFileFacts.Valid(baseline)) return baseline;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }

        loadedDigests.Clear();
        return null;
    }

    internal bool TryGet(string contentHash, string path, string expectedDigest, out SourceReaderFileFacts facts)
    {
        facts = null!;
        if (!IsHash(contentHash) || RecordPath(contentHash) is not { } recordPath) return false;
        try
        {
            var json = SourceReaderStoredPayload.DecodeFile(recordPath, entryByteCeiling);
            if (json is null) return false;
            var record = JsonSerializer.Deserialize<FileRecord>(json);
            if (record is null || record.FormatVersion != FormatVersion ||
                record.ContentHash != contentHash ||
                record.FactsByPath?.GetValueOrDefault(path) is not { } payload ||
                payload.Digest != expectedDigest ||
                payload.Digest != RecordDigest(contentHash, path, payload.Facts)) return false;
            if (payload.Facts.Deserialize<SourceReaderFileFacts>() is not { } stored ||
                stored.Path != path || stored.ContentHash != contentHash ||
                !SourceReaderFileFacts.WellFormed(stored)) return false;
            facts = stored;
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    internal void Publish(string key, SourceReaderFileFacts[] files,
        IReadOnlyDictionary<SourceReaderFileFacts, string> loadedDigests)
    {
        if (_root is null || !SourceReaderFileFacts.Valid(files)) return;

        var maxEntryBytes = Math.Min(entryByteCeiling, totalByteCeiling);
        var staged = new Dictionary<string, (string Path, long Length)>(StringComparer.Ordinal);
        string? stagedPublication = null;
        try
        {
            var root = Directory.CreateDirectory(_root);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0) return;
            var records = root.CreateSubdirectory("records");
            var publications = root.CreateSubdirectory("publications");
            if (((records.Attributes | publications.Attributes) & FileAttributes.ReparsePoint) != 0)
                return;

            var groups = files.GroupBy(file => file.ContentHash, StringComparer.Ordinal).ToArray();
            var entries = new List<PublicationEntry>(files.Length);
            foreach (var group in groups)
            {
                if (group.All(loadedDigests.ContainsKey))
                {
                    entries.AddRange(group.Select(file => new PublicationEntry(file.Path, group.Key, loadedDigests[file])));
                    continue;
                }

                // A fresh payload replaces the entire hash record, including any reused paths.
                var record = CreateRecord(group);
                if (!TryStageRecord(group.Key, record)) return;
                entries.AddRange(group.Select(file => new PublicationEntry(file.Path, group.Key, record.FactsByPath[file.Path].Digest)));
            }

            var publicationPath = PublicationPath(key)!;
            var inventory = entries.ToArray();
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new Publication(FormatVersion, key, inventory, PublicationDigest(key, inventory)));
            if (payload.LongLength > maxEntryBytes) return;
            stagedPublication = Stage(publicationPath, payload);

            using var lease = AcquirePublicationLease(root);
            // A reused record can have been evicted since extraction. Check the complete
            // publication footprint under the lease before moving any staged files.
            var remainingBytes = totalByteCeiling - payload.LongLength;
            foreach (var group in groups)
            {
                if (!staged.TryGetValue(group.Key, out var record))
                {
                    var existing = new FileInfo(RecordPath(group.Key)!);
                    if (existing.Exists)
                    {
                        var length = existing.Length;
                        if (length > maxEntryBytes || length > remainingBytes) return;
                        remainingBytes -= length;
                        continue;
                    }

                    if (!TryStageRecord(group.Key, CreateRecord(group))) return;
                    record = staged[group.Key];
                }
                if (record.Length > remainingBytes) return;
                remainingBytes -= record.Length;
            }

            string? published = null;
            try
            {
                foreach (var (hash, record) in staged)
                    File.Move(record.Path, RecordPath(hash)!, overwrite: true);
                File.Move(stagedPublication, publicationPath, overwrite: true);
                published = publicationPath;
            }
            finally
            {
                Prune(records, publications, published);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        finally
        {
            foreach (var record in staged.Values) Delete(record.Path);
            if (stagedPublication is not null) Delete(stagedPublication);
        }

        bool TryStageRecord(string hash, FileRecord record)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(record);
            if (json.LongLength > entryByteCeiling) return false;
            var payload = SourceReaderStoredPayload.Encode(json);
            if (payload.LongLength > maxEntryBytes) return false;
            staged.Add(hash, (Stage(RecordPath(hash)!, payload), payload.LongLength));
            return true;
        }
    }

    private static FileRecord CreateRecord(IGrouping<string, SourceReaderFileFacts> group)
    {
        var factsByPath = group.ToDictionary(file => file.Path, file =>
        {
            var facts = JsonSerializer.SerializeToElement(file);
            return new FilePayload(facts, RecordDigest(group.Key, file.Path, facts));
        }, StringComparer.Ordinal);
        return new(FormatVersion, group.Key, factsByPath);
    }

    private static string RecordDigest(string contentHash, string path, JsonElement facts) =>
        SourceReaderFileFacts.Hash(FormattableString.Invariant($"{FormatVersion}:{contentHash}:") +
            JsonSerializer.Serialize(path) + facts.GetRawText());

    private static string PublicationDigest(string key, PublicationEntry[] entries) =>
        SourceReaderFileFacts.Hash(key + JsonSerializer.Serialize(entries));

    private static bool IsHash(string? hash) =>
        hash is { Length: 64 } && hash.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    private static IOrderedEnumerable<FileInfo> ListPublications(DirectoryInfo publications) =>
        NewestFirst(publications.EnumerateFiles("*.json").Where(IsOwnedGeneration),
            file => file.LastWriteTimeUtc, file => file.Name);

    private static Publication? ReadPublication(FileInfo file)
    {
        try
        {
            using var stream = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var publication = JsonSerializer.Deserialize<Publication>(stream);
            if (publication is null || publication.FormatVersion != FormatVersion ||
                publication.Key != Path.GetFileNameWithoutExtension(file.Name) || publication.Entries is null ||
                publication.Entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Path) ||
                    !IsHash(entry.ContentHash) || !IsHash(entry.Digest)) ||
                publication.Entries.Select(entry => entry.Path).Distinct(StringComparer.Ordinal).Count() != publication.Entries.Length ||
                publication.Digest != PublicationDigest(publication.Key, publication.Entries)) return null;
            return publication;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    private void Prune(DirectoryInfo records, DirectoryInfo publications, string? published)
    {
        var newest = ListPublications(publications).ToArray();
        var recordFiles = records.EnumerateFiles("*.json").Where(IsOwnedGeneration)
            .ToDictionary(file => Path.GetFileNameWithoutExtension(file.Name), StringComparer.Ordinal);
        var retainedHashes = new HashSet<string>(StringComparer.Ordinal);
        var retainedCount = 0;
        var remainingBytes = totalByteCeiling;
        // Reserve a slot for the just-published inventory even when timestamps tie.
        foreach (var file in newest.OrderByDescending(file => file.FullName == published))
        {
            if (retainedCount < RetainedPublications && remainingBytes > 0 && ReadPublication(file) is { } publication)
            {
                var hashes = publication.Entries.Select(entry => entry.ContentHash)
                    .Distinct(StringComparer.Ordinal).Where(hash => !retainedHashes.Contains(hash)).ToArray();
                var bytes = file.Length + hashes.Sum(hash => recordFiles.GetValueOrDefault(hash)?.Length ?? 0);
                if (bytes <= remainingBytes)
                {
                    retainedCount++;
                    remainingBytes -= bytes;
                    retainedHashes.UnionWith(hashes);
                    continue;
                }

                // Evict the whole older suffix once a readable publication exceeds the budget.
                remainingBytes = 0;
            }
            Delete(file.FullName);
        }
        foreach (var (hash, file) in recordFiles)
            if (!retainedHashes.Contains(hash)) Delete(file.FullName);
    }

    private static string Stage(string destination, byte[] payload)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, payload);
            return temporary;
        }
        catch
        {
            Delete(temporary);
            throw;
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* Retry eviction on the next publication. */ }
        catch (UnauthorizedAccessException) { /* A locked entry must not prevent other evictions. */ }
    }

    private sealed record FileRecord(
        [property: JsonRequired] int FormatVersion,
        [property: JsonRequired] string ContentHash,
        [property: JsonRequired] Dictionary<string, FilePayload> FactsByPath);

    private sealed record FilePayload(
        [property: JsonRequired] JsonElement Facts,
        [property: JsonRequired] string Digest);

    private sealed record Publication(int FormatVersion, string Key, PublicationEntry[] Entries, string Digest);

    private sealed record PublicationEntry(string Path, string ContentHash, string Digest);
}

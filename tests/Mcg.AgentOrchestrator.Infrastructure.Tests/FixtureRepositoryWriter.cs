using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Writes SHA-1 loose blobs, nested trees, commits, loose refs, symbolic HEAD, reflogs,
/// working files and a checksummed version 2 index for regular files (100644).
/// Linked worktrees share loose objects and branch refs with the common directory.
/// Packs, packed refs, per-worktree refs other than HEAD, worktree configuration,
/// SHA-256, non-regular modes and index versions 3/4 or semantic extensions are unsupported.
/// </summary>
internal sealed class FixtureRepositoryWriter
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal FixtureRepositoryWriter(string repository)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository));
        DotGit = Path.Combine(Root, ".git");
        GitDirectory = File.Exists(DotGit) ? ReadDirectoryPointer(DotGit, "gitdir: ") : DotGit;
        var commonPointer = Path.Combine(GitDirectory, "commondir");
        IsLinkedWorktree = Path.Exists(commonPointer);
        if (GitDirectory != DotGit && !IsLinkedWorktree)
            throw new InvalidDataException("Unsupported separate fixture Git directory.");
        CommonDirectory = IsLinkedWorktree ? ReadDirectoryPointer(commonPointer) : GitDirectory;
    }

    internal string Root { get; }
    internal string DotGit { get; }
    internal string GitDirectory { get; }
    internal string CommonDirectory { get; }
    internal bool IsLinkedWorktree { get; }

    internal static string ReadDirectoryPointer(string file, string prefix = "")
    {
        var text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file));
        if (text.EndsWith('\n')) text = text[..^1];
        if (text.EndsWith('\r')) text = text[..^1];
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid fixture Git directory pointer.");
        var path = text[prefix.Length..];
        if (path.Length == 0 || path != path.Trim() || path.Any(char.IsControl) || path.StartsWith('\uFEFF') ||
            Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Invalid fixture Git directory pointer.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, Path.GetDirectoryName(file)!));
    }
    internal sealed record Identity(string Name, string Email, DateTimeOffset Date)
    {
        internal string Header => $"{Name} <{Email}> {Date.ToUnixTimeSeconds()} {Date.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "")}";
    }

    internal void Initialize(string branch = "main", string? templates = null)
    {
        ValidateRef("refs/heads/" + branch);
        if (Path.Exists(DotGit))
            throw new IOException("Fixture repository already exists.");
        Directory.CreateDirectory(GitDirectory);
        if (templates is not null) CopyDirectory(templates, GitDirectory);
        foreach (var path in new[] { "objects/info", "objects/pack", "refs/heads", "refs/tags", "info", "hooks" })
            Directory.CreateDirectory(Path.Combine(GitDirectory, path));
        File.WriteAllText(Path.Combine(GitDirectory, "HEAD"), $"ref: refs/heads/{branch}\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(GitDirectory, "config"),
            "[core]\n\trepositoryformatversion = 0\n\tfilemode = " + (OperatingSystem.IsWindows() ? "false" : "true") +
            "\n\tbare = false\n\tlogallrefupdates = true\n" +
            (OperatingSystem.IsWindows() ? "\tsymlinks = false\n\tignorecase = true\n" : ""), Encoding.ASCII);
    }

    internal string WriteBlob(byte[] bytes) => WriteObject("blob", bytes);
    internal static string HashBlob(byte[] bytes) => ObjectId(ObjectBytes("blob", bytes));

    internal string WriteTree(IReadOnlyDictionary<string, string> files)
    {
        foreach (var path in files.Keys) ValidatePath(path);
        return WriteDirectory(files);
    }

    private string WriteDirectory(IReadOnlyDictionary<string, string> files)
    {
        var entries = new List<(string Name, string Mode, string Id)>();
        foreach (var group in files.GroupBy(pair => pair.Key.Split('/')[0], StringComparer.Ordinal))
        {
            var name = group.Key;
            if (group.Any(pair => pair.Key == name))
            {
                if (group.Count() != 1) throw new InvalidDataException("Tree has a file/directory collision.");
                entries.Add((name, "100644", group.Single().Value));
            }
            else
                entries.Add((name, "40000", WriteDirectory(group.ToDictionary(
                    pair => pair.Key[(name.Length + 1)..], pair => pair.Value, StringComparer.Ordinal))));
        }
        using var body = new MemoryStream();
        foreach (var entry in entries.OrderBy(entry => entry.Name + (entry.Mode == "40000" ? "/" : ""), StringComparer.Ordinal))
        {
            body.Write(Encoding.UTF8.GetBytes($"{entry.Mode} {entry.Name}\0"));
            body.Write(Convert.FromHexString(entry.Id));
        }
        return WriteObject("tree", body.ToArray());
    }

    internal string WriteCommit(string tree, IReadOnlyList<string> parents, string message,
        Identity author, Identity committer)
    {
        ValidateId(tree);
        foreach (var parent in parents) ValidateId(parent);
        var body = new StringBuilder($"tree {tree}\n");
        foreach (var parent in parents) body.Append($"parent {parent}\n");
        body.Append($"author {author.Header}\ncommitter {committer.Header}\n\n{message.TrimEnd('\n')}\n");
        return WriteObject("commit", Encoding.UTF8.GetBytes(body.ToString()));
    }

    internal string WriteSnapshot(IReadOnlyDictionary<string, byte[]> files, IReadOnlyList<string> parents,
        string message, Identity identity)
    {
        var blobs = files.ToDictionary(pair => pair.Key, pair => WriteBlob(pair.Value), StringComparer.Ordinal);
        return WriteCommit(WriteTree(blobs), parents, message, identity, identity);
    }

    // Commits explicit regular fixture files whose worktree bytes are already their intended blob bytes.
    internal string CommitFiles(IEnumerable<string> paths, string message, Identity identity, bool allowEmpty = false)
    {
        var reference = HeadReference() ?? throw new InvalidDataException("Fixture commit requires a branch.");
        var previous = ReadRef(reference) ?? throw new InvalidDataException("Fixture commit requires a seeded branch.");
        var files = ReadCommitFiles(previous);
        if (File.Exists(Path.Combine(GitDirectory, "MERGE_HEAD")) ||
            File.Exists(Path.Combine(CommonDirectory, "info", "attributes")) ||
            files.Keys.Any(IsAttributesPath))
            throw new InvalidDataException("Fixture commit requires a plain checkout without Git attributes.");

        var changes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var config = File.ReadAllText(Path.Combine(CommonDirectory, "config"));
        foreach (var path in paths)
        {
            ValidatePath(path);
            var file = Path.Combine(Root, path);
            for (var directory = Path.GetDirectoryName(file)!; ; directory = Path.GetDirectoryName(directory)!)
            {
                if (File.Exists(Path.Combine(directory, ".gitattributes")) || IsAttributesPath(path))
                    throw new InvalidDataException("Fixture commit encountered Git attributes.");
                if (directory == Root) break;
            }
            var bytes = File.ReadAllBytes(file);
            if (bytes.Contains((byte)'\r') && !config.Contains("\tautocrlf = false\n", StringComparison.Ordinal))
                throw new InvalidDataException("Fixture commit requires disabled newline conversion for CR bytes.");
            changes.Add(path, bytes);
        }

        if (!allowEmpty && changes.All(change =>
            files.TryGetValue(change.Key, out var blob) && blob == HashBlob(change.Value)))
            throw new InvalidDataException("Fixture commit has no changes.");
        foreach (var (path, bytes) in changes)
            files[path] = WriteBlob(bytes);
        var head = WriteCommit(WriteTree(files), [previous], message, identity, identity);
        WriteIndex(files);
        WriteRef(reference, head);
        var subject = $"commit: {message}";
        AppendReflog(reference, previous, head, identity, subject);
        AppendReflog("HEAD", previous, head, identity, subject);
        AtomicWrite(Path.Combine(GitDirectory, "COMMIT_EDITMSG"), Encoding.UTF8.GetBytes(message + "\n"));
        return head;

        static bool IsAttributesPath(string path) =>
            Path.GetFileName(path).Equals(".gitattributes", StringComparison.OrdinalIgnoreCase);
    }

    internal void SelectTip(string branch, string commit)
    {
        ValidateRef("refs/heads/" + branch);
        var files = ReadCommitFiles(commit);
        foreach (var (path, id) in files)
        {
            var target = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, ReadObject(id, "blob"));
        }
        // Selecting a new tip removes only files tracked by the old index.
        if (TryReadIndex(out var previous))
            foreach (var path in previous.Keys.Except(files.Keys, StringComparer.Ordinal))
                File.Delete(Path.Combine(Root, path));
        WriteIndex(files);
        WriteRef("refs/heads/" + branch, commit);
        WriteHead(branch);
    }

    internal void WriteHead(string branch)
    {
        ValidateRef("refs/heads/" + branch);
        AtomicWrite(Path.Combine(GitDirectory, "HEAD"), Encoding.ASCII.GetBytes($"ref: refs/heads/{branch}\n"));
    }

    internal void ApplyCheckoutFiles(Dictionary<string, string> target, string[] deleted,
        Dictionary<string, byte[]> written)
    {
        foreach (var path in deleted)
        {
            var absolute = Path.Combine(Root, path);
            File.Delete(absolute);
            for (var directory = Path.GetDirectoryName(absolute)!;
                directory != Root && !Directory.EnumerateFileSystemEntries(directory).Any();
                directory = Path.GetDirectoryName(directory)!)
                Directory.Delete(directory);
        }
        foreach (var (path, bytes) in written)
        {
            var absolute = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllBytes(absolute, bytes);
        }
        WriteIndex(target);
    }

    internal string? ReadHeadId()
    {
        if (HeadReference() is { } reference) return ReadRef(reference);
        var id = File.ReadAllText(Path.Combine(GitDirectory, "HEAD")).Trim();
        ValidateId(id);
        return id;
    }

    internal void CreateLinkedWorktree(string target, string registration, string? reference, string commit,
        IReadOnlyDictionary<string, byte[]> contents, IReadOnlyDictionary<string, string> blobs, Identity identity)
    {
        var dotGit = Path.Combine(target, ".git");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(registration)!);
        // A second writer racing to register the same name must not overwrite its pointers.
        using var registrationLock = new FileStream(registration + ".lock", FileMode.CreateNew, FileAccess.Write);
        try
        {
            if (Path.Exists(registration)) throw new IOException("Fixture worktree registration already exists.");
            WriteLine(Path.Combine(registration, "gitdir"), dotGit.Replace('\\', '/'));
            WriteLine(Path.Combine(registration, "commondir"), "../..");
            WriteLine(Path.Combine(registration, "HEAD"), reference is null ? commit : "ref: " + reference);
            Directory.CreateDirectory(Path.Combine(registration, "refs"));
            WriteLine(dotGit, "gitdir: " + registration.Replace('\\', '/'));
            foreach (var (path, bytes) in contents)
            {
                var file = Path.Combine(target, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                stream.Write(bytes);
            }
            var linked = new FixtureRepositoryWriter(target);
            linked.WriteIndex(blobs);
            WriteLine(Path.Combine(registration, "ORIG_HEAD"), commit);
            linked.AppendReflog("HEAD", null, commit, identity, "");
            if (reference is not null)
                linked.AppendReflog("HEAD", commit, commit, identity, "reset: moving to HEAD");
        }
        finally
        {
            registrationLock.Dispose();
            File.Delete(registration + ".lock");
        }

        static void WriteLine(string path, string line) => AtomicWrite(path, Encoding.UTF8.GetBytes(line + "\n"));
    }

    internal void RemoveLinkedWorktree()
    {
        if (!IsLinkedWorktree) throw new InvalidOperationException("Expected a linked fixture checkout.");
        Directory.Delete(Root, recursive: true);
        Directory.Delete(GitDirectory, recursive: true);
        var registrations = Path.GetDirectoryName(GitDirectory)!;
        if (!Directory.EnumerateFileSystemEntries(registrations).Any())
            Directory.Delete(registrations);
    }

    internal void WriteRef(string reference, string id)
    {
        ValidateRef(reference);
        ValidateId(id);
        AtomicWrite(Path.Combine(CommonDirectory, reference), Encoding.ASCII.GetBytes(id + "\n"));
    }

    internal void AppendReflog(string reference, string? oldId, string newId, Identity identity, string subject)
    {
        if (reference != "HEAD") ValidateRef(reference);
        var path = Path.Combine(reference == "HEAD" ? GitDirectory : CommonDirectory, "logs", reference);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, $"{oldId ?? new string('0', 40)} {newId} {identity.Header}{(subject.Length == 0 ? "" : "\t" + subject)}\n", new UTF8Encoding(false));
    }

    internal string? HeadReference()
    {
        var text = File.ReadAllText(Path.Combine(GitDirectory, "HEAD")).Trim();
        return text.StartsWith("ref: refs/heads/", StringComparison.Ordinal) ? text[5..] : null;
    }

    internal string? ReadRef(string reference)
    {
        ValidateRef(reference);
        var path = Path.Combine(CommonDirectory, reference);
        if (!File.Exists(path)) return null;
        var id = File.ReadAllText(path).Trim();
        ValidateId(id);
        return id;
    }

    internal Dictionary<string, string> ReadCommitFiles(string commit)
    {
        var body = Encoding.UTF8.GetString(ReadObject(commit, "commit"));
        if (!body.StartsWith("tree ", StringComparison.Ordinal)) throw new InvalidDataException("Commit has no tree.");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        ReadTree(body.Substring(5, 40), "", files);
        return files;
    }

    private void ReadTree(string id, string prefix, Dictionary<string, string> files)
    {
        foreach (var (mode, entry, child) in ReadTreeEntries(ReadObject(id, "tree")))
        {
            var name = prefix + entry;
            ValidatePath(name);
            if (mode == "40000") ReadTree(child, name + "/", files);
            else if (mode == "100644") files.Add(name, child);
            else throw new InvalidDataException("Unsupported tree mode.");
        }
    }

    internal static IEnumerable<(string Mode, string Name, string Id)> ReadTreeEntries(byte[] tree)
    {
        var offset = 0;
        while (offset < tree.Length)
        {
            var space = Array.IndexOf(tree, (byte)' ', offset);
            var end = Array.IndexOf(tree, (byte)0, space + 1);
            if (space < offset || end < space || end + 21 > tree.Length) throw new InvalidDataException("Invalid tree.");
            var mode = Encoding.ASCII.GetString(tree, offset, space - offset);
            var name = Encoding.UTF8.GetString(tree, space + 1, end - space - 1);
            var child = Convert.ToHexStringLower(tree.AsSpan(end + 1, 20));
            yield return (mode, name, child);
            offset = end + 21;
        }
    }

    internal byte[] ReadObject(string id, string expectedType)
    {
        ValidateId(id);
        using var input = File.OpenRead(Path.Combine(CommonDirectory, "objects", id[..2], id[2..]));
        using var compressed = new ZLibStream(input, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        compressed.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var end = Array.IndexOf(bytes, (byte)0);
        if (end < 0 || Encoding.ASCII.GetString(bytes, 0, end) != $"{expectedType} {bytes.Length - end - 1}" ||
            ObjectId(bytes) != id)
            throw new InvalidDataException("Invalid loose object.");
        return bytes[(end + 1)..];
    }

    private string WriteObject(string type, byte[] body)
    {
        var bytes = ObjectBytes(type, body);
        var id = ObjectId(bytes);
        var path = Path.Combine(CommonDirectory, "objects", id[..2], id[2..]);
        if (File.Exists(path)) return id;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = File.Create(temporary))
            using (var compressed = new ZLibStream(output, CompressionLevel.Optimal)) compressed.Write(bytes);
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
            File.SetAttributes(path, FileAttributes.ReadOnly);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return id;
    }

    private static byte[] ObjectBytes(string type, byte[] body) =>
        Encoding.ASCII.GetBytes($"{type} {body.Length}\0").Concat(body).ToArray();

    private static string ObjectId(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

    internal void WriteIndex(IReadOnlyDictionary<string, string> files, IReadOnlyDictionary<string, byte[]>? refreshedFiles = null)
    {
        using var body = new MemoryStream();
        body.Write("DIRC"u8);
        WriteUInt(body, 2);
        WriteUInt(body, checked((uint)files.Count));
        Span<byte> flags = stackalloc byte[2];
        foreach (var (path, id) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ValidatePath(path);
            ValidateId(id);
            var start = body.Position;
            var info = new FileInfo(Path.Combine(Root, path));
            var matches = (refreshedFiles is null || refreshedFiles.ContainsKey(path)) &&
                info.Exists && HashBlob(File.ReadAllBytes(info.FullName)) == id;
            WriteTime(body, matches ? info.CreationTimeUtc : DateTime.UnixEpoch);
            WriteTime(body, matches ? info.LastWriteTimeUtc : DateTime.UnixEpoch);
            WriteUInt(body, 0); // dev
            WriteUInt(body, 0); // ino
            WriteUInt(body, 0x81a4); // regular 0644
            WriteUInt(body, 0); // uid
            WriteUInt(body, 0); // gid
            WriteUInt(body, matches ? checked((uint)info.Length) : 0);
            body.Write(Convert.FromHexString(id));
            var name = Encoding.UTF8.GetBytes(path);
            BinaryPrimitives.WriteUInt16BigEndian(flags, (ushort)Math.Min(name.Length, 0xfff));
            body.Write(flags);
            body.Write(name);
            do { body.WriteByte(0); } while ((body.Position - start) % 8 != 0);
        }
        var bytes = body.ToArray();
        AtomicWrite(Path.Combine(GitDirectory, "index"), bytes.Concat(SHA1.HashData(bytes)).ToArray());
    }

    internal bool TryReadIndex(out Dictionary<string, string> files)
    {
        var path = Path.Combine(GitDirectory, "index");
        if (File.Exists(path)) return TryReadIndex(File.ReadAllBytes(path), out files);
        files = new(StringComparer.Ordinal);
        return true;
    }

    private static bool TryReadIndex(byte[] bytes, out Dictionary<string, string> files,
        List<(string Path, string Id, int Offset)>? refreshEntries = null)
    {
        files = new(StringComparer.Ordinal);
        if (bytes.Length < 32 || !bytes.AsSpan(0, 4).SequenceEqual("DIRC"u8) ||
            ReadUInt(bytes, 4) != 2 || !SHA1.HashData(bytes.AsSpan(0, bytes.Length - 20)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length - 20)))
            return false;
        var count = ReadUInt(bytes, 8);
        var offset = 12;
        string? previous = null;
        for (var i = 0u; i < count; i++)
        {
            if (offset + 62 >= bytes.Length - 20 || ReadUInt(bytes, offset + 24) != 0x81a4) return false;
            var flags = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 60, 2));
            if ((flags & 0xf000) != 0) return false; // stages, extended or assume-valid
            var end = Array.IndexOf(bytes, (byte)0, offset + 62);
            if (end < 0 || end >= bytes.Length - 20) return false;
            var name = Encoding.UTF8.GetString(bytes, offset + 62, end - offset - 62);
            ValidatePath(name);
            var next = offset + ((end - offset + 1 + 7) / 8) * 8;
            var id = Convert.ToHexStringLower(bytes.AsSpan(offset + 40, 20));
            if (refreshEntries is not null)
            {
                if (next > bytes.Length - 20 || flags != Math.Min(end - offset - 62, 0xfff) ||
                    bytes.AsSpan(end, next - end).ContainsAnyExcept((byte)0) ||
                    string.CompareOrdinal(previous, name) >= 0) return false;
                refreshEntries.Add((name, id, offset));
                previous = name;
            }
            if (!files.TryAdd(name, id)) return false;
            offset = next;
        }
        while (offset < bytes.Length - 20)
        {
            // Git's disposable cache-tree is safe to drop when rebuilding an index.
            if (offset + 8 > bytes.Length - 20 || Encoding.ASCII.GetString(bytes, offset, 4) != "TREE") return false;
            var size = ReadUInt(bytes, offset + 4);
            if (size > bytes.Length - 20 - offset - 8) return false;
            if (refreshEntries is not null)
            {
                // Only a canonical single-node TREE is proven to survive Git's rewrite verbatim.
                var tree = bytes.AsSpan(offset + 8, (int)size);
                var valid = Encoding.ASCII.GetBytes($"\0{count.ToString(System.Globalization.CultureInfo.InvariantCulture)} 0\n");
                if (offset + 8 + size != bytes.Length - 20 ||
                    !(tree.SequenceEqual("\0-1 0\n"u8) || tree.Length == valid.Length + 20 && tree.StartsWith(valid)))
                    return false;
            }
            offset += 8 + (int)size;
        }
        return offset == bytes.Length - 20;
    }

    internal bool TryPlanIndexRefresh(bool trustCreationTime, out Action? action)
    {
        action = null;
        var index = Path.Combine(GitDirectory, "index");
        if (!File.Exists(index) || Path.Exists(index + ".lock")) return false;
        var indexTime = IndexTime(File.GetLastWriteTimeUtc(index)).Seconds;
        var original = File.ReadAllBytes(index);
        var entries = new List<(string Path, string Id, int Offset)>();
        if (!TryReadIndex(original, out var staged, entries) ||
            staged.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != staged.Count ||
            !TryReadTracked(staged.Keys, out var tracked)) return false;

        byte[]? replacement = null;
        foreach (var (name, id, offset) in entries)
        {
            if (!tracked.TryGetValue(name, out var content) || HashBlob(content) != id) return false;
            var info = new FileInfo(Path.Combine(Root, name));
            if (!info.Exists || info.Length != content.LongLength || content.LongLength > uint.MaxValue) return false;
            var (mtime, mtimeNanos) = IndexTime(info.LastWriteTimeUtc);
            var (ctime, ctimeNanos) = IndexTime(info.CreationTimeUtc);
            var oldMtime = ReadUInt(original, offset + 8);
            var oldSize = ReadUInt(original, offset + 36);
            if ((mtime, mtimeNanos).CompareTo((oldMtime, ReadUInt(original, offset + 12))) < 0 ||
                oldSize != 0 && oldSize != info.Length) return false;

            // Git for Windows records nanoseconds but compares stat times at second resolution.
            // Device is ignored for matching; Windows supplies zero for the remaining identity fields.
            if (mtime == oldMtime && (!trustCreationTime || ctime == ReadUInt(original, offset)) &&
                oldSize == info.Length && ReadUInt(original, offset + 20) == 0 &&
                ReadUInt(original, offset + 28) == 0 && ReadUInt(original, offset + 32) == 0) continue;
            if (mtime == 0 || ctime == 0 || mtime >= indexTime) return false;

            replacement ??= (byte[])original.Clone();
            var stat = replacement.AsSpan(offset, 40);
            BinaryPrimitives.WriteUInt32BigEndian(stat, ctime);
            BinaryPrimitives.WriteUInt32BigEndian(stat[4..], ctimeNanos);
            BinaryPrimitives.WriteUInt32BigEndian(stat[8..], mtime);
            BinaryPrimitives.WriteUInt32BigEndian(stat[12..], mtimeNanos);
            stat[16..24].Clear(); // dev, ino
            stat[28..36].Clear(); // uid, gid
            BinaryPrimitives.WriteUInt32BigEndian(stat[36..], (uint)info.Length);
        }

        if (replacement is null) action = () => { };
        else
        {
            // Git for Windows can replace a read-only destination; File.Move cannot.
            if ((File.GetAttributes(index) & FileAttributes.ReadOnly) != 0) return false;
            SHA1.HashData(replacement.AsSpan(0, replacement.Length - 20), replacement.AsSpan(replacement.Length - 20));
            action = () => AtomicWrite(index, replacement, original);
        }
        return true;
    }

    internal bool TryScanWorktree(Dictionary<string, string> staged, bool ignoreCase,
        out (HashSet<string> Files, HashSet<string> Directories, HashSet<string> Ignored,
            HashSet<string> TrackedDirectories, HashSet<string> NestedWorktrees, bool HasIgnoreFiles) scan)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var ignored = new HashSet<string>(StringComparer.Ordinal);
        var trackedDirectories = new HashSet<string>(StringComparer.Ordinal);
        var nestedWorktrees = new HashSet<string>(StringComparer.Ordinal);
        scan = (files, directories, ignored, trackedDirectories, nestedWorktrees, false);

        var rules = new List<(string Directory, Regex Pattern, bool Negated, bool DirectoryOnly)>();
        if (!PushIgnoreRules(Path.Combine(CommonDirectory, "info", "exclude"), "")) return false;
        var hasIgnoreFiles = rules.Count > 0;
        var spellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in staged.Keys)
        {
            if (!SafeFixturePath(path) || IsAttributesFile(path)) return false;
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                var directory = path[..slash];
                if (staged.ContainsKey(directory) || !MatchSpelling(directory)) return false;
                trackedDirectories.Add(directory);
            }
            if (!MatchSpelling(path)) return false;
        }

        if (!Visit(Root, "")) return false;
        scan.HasIgnoreFiles = hasIgnoreFiles;
        return true;

        bool Visit(string directory, string relativeDirectory)
        {
            var inheritedRuleCount = rules.Count;
            var ignoreFile = Path.Combine(directory, ".gitignore");
            hasIgnoreFiles |= Path.Exists(ignoreFile);
            if (!PushIgnoreRules(ignoreFile, relativeDirectory)) return false;
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var name = Path.GetFileName(path);
                if (relativeDirectory.Length == 0 && name == ".git") continue;
                var relative = relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name;
                var attributes = File.GetAttributes(path);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    IsAttributesFile(relative) ||
                    name.Any(c => c > 127) ||
                    !MatchSpelling(relative) ||
                    (isDirectory ? staged.ContainsKey(relative) : trackedDirectories.Contains(relative))) return false;

                if (!staged.ContainsKey(relative) && IsIgnored(relative, isDirectory))
                {
                    ignored.Add(relative);
                    continue;
                }
                if (!SafeFixturePath(relative) || (attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (isDirectory)
                {
                    directories.Add(relative);
                    var dotGit = Path.Combine(path, ".git");
                    if (File.Exists(dotGit))
                    {
                        if (trackedDirectories.Contains(relative) || !IsRegisteredWorktree(path, dotGit)) return false;
                        nestedWorktrees.Add(relative);
                        continue;
                    }
                    if (!Visit(path, relative)) return false;
                }
                else files.Add(relative);
            }
            rules.RemoveRange(inheritedRuleCount, rules.Count - inheritedRuleCount);
            return true;
        }

        bool MatchSpelling(string path) => spellings.TryAdd(path, path) || spellings[path] == path;

        bool PushIgnoreRules(string file, string directory)
        {
            if (!Path.Exists(file)) return true;
            if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
            var text = StrictUtf8.GetString(File.ReadAllBytes(file)).TrimStart('\uFEFF');
            foreach (var line in text.Split('\n'))
            {
                var pattern = (line.EndsWith('\r') ? line[..^1] : line).TrimEnd(' ');
                if (pattern.Length == 0 || pattern[0] == '#') continue;
                var negated = pattern[0] == '!';
                if (negated) pattern = pattern[1..];
                var directoryOnly = pattern.EndsWith('/');
                if (directoryOnly) pattern = pattern[..^1];
                var anchored = pattern.StartsWith('/');
                if (anchored) pattern = pattern[1..];
                if (pattern.Length == 0) continue;
                if (pattern.Length > 128 || pattern.IndexOfAny(['\\', '[']) >= 0 || pattern.Contains("**", StringComparison.Ordinal) ||
                    pattern.Any(c => c < ' ' || c > '~')) return false;

                var expression = Regex.Escape(pattern).Replace("\\*", "[^/]*", StringComparison.Ordinal)
                    .Replace("\\?", "[^/]", StringComparison.Ordinal);
                var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
                if (ignoreCase) options |= RegexOptions.IgnoreCase;
                if (!anchored && !pattern.Contains('/')) expression = "(?:[\\s\\S]*/)?" + expression;
                rules.Add((directory, new Regex("\\A" + expression + "\\z", options), negated, directoryOnly));
            }
            return true;
        }

        bool IsIgnored(string path, bool directory)
        {
            for (var i = rules.Count - 1; i >= 0; i--)
            {
                var rule = rules[i];
                if (rule.DirectoryOnly && !directory) continue;
                var relative = rule.Directory.Length == 0 ? path : path[(rule.Directory.Length + 1)..];
                if (rule.Pattern.IsMatch(relative)) return !rule.Negated;
            }
            return false;
        }
    }

    private static bool IsRegisteredWorktree(string root, string dotGit)
    {
        if ((File.GetAttributes(dotGit) & FileAttributes.ReparsePoint) != 0) return false;
        var nested = new FixtureRepositoryWriter(root);
        var registration = nested.GitDirectory;
        var backlink = Path.Combine(registration, "gitdir");
        return nested.IsLinkedWorktree &&
            string.Equals(Path.GetDirectoryName(registration), Path.Combine(nested.CommonDirectory, "worktrees"),
                StringComparison.OrdinalIgnoreCase) &&
            File.Exists(backlink) && (File.GetAttributes(backlink) & FileAttributes.ReparsePoint) == 0 &&
            string.Equals(ReadDirectoryPointer(backlink), dotGit, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(Path.Combine(nested.CommonDirectory, "objects")) &&
            Directory.Exists(Path.Combine(nested.CommonDirectory, "refs")) && nested.ReadHeadId() is not null;
    }

    internal bool TryReadTracked(IEnumerable<string> paths, out Dictionary<string, byte[]> content)
    {
        content = new(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!SafeFixturePath(path) || IsAttributesFile(path) || HasWorkingAttributes(path)) return false;
            // An absent ancestor is a deletion. A reparse point or a directory/file replacement
            // needs git's type-change handling, even when the original leaf is no longer present.
            var absolute = Root;
            var parts = path.Split('/');
            for (var i = 0; i < parts.Length; i++)
            {
                absolute = Path.Combine(absolute, parts[i]);
                if (!Path.Exists(absolute)) break;
                var attributes = File.GetAttributes(absolute);
                var isLeaf = i == parts.Length - 1;
                if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                    ((attributes & FileAttributes.Directory) != 0) == isLeaf) return false;
                if (isLeaf) content.Add(path, File.ReadAllBytes(absolute));
            }
        }
        return true;
    }

    internal static bool SafeFixturePath(string path) => path.Split('/').All(part =>
        Regex.IsMatch(part, "^[a-zA-Z0-9_.-]+$") && part is not ("." or "..") &&
        !part.EndsWith('.') && !part.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
        !Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase));

    internal static bool IsAttributesFile(string path) =>
        Path.GetFileName(path).Equals(".gitattributes", StringComparison.OrdinalIgnoreCase);

    internal bool HasWorkingAttributes(string path)
    {
        for (var directory = Path.GetDirectoryName(Path.Combine(Root, path)); directory is not null;
             directory = directory == Root ? null : Path.GetDirectoryName(directory))
            if (File.Exists(Path.Combine(directory, ".gitattributes"))) return true;
        return false;
    }

    internal static void AtomicWrite(string path, byte[] bytes) => AtomicWrite(path, bytes, expected: null);

    internal void AppendConfig(byte[] expected, byte[] suffix)
    {
        byte[] bytes = [.. expected, .. suffix];
        AtomicWrite(Path.Combine(CommonDirectory, "config"), bytes, expected);
    }

    private static void AtomicWrite(string path, byte[] bytes, byte[]? expected)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lockPath = path + ".lock";
        // Only clean up after acquiring the lock and before a successful rename releases it.
        var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                if (expected is not null && !File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
                    throw new IOException(Path.GetFileName(path) == "index"
                        ? "Fixture index changed before refresh."
                        : "Fixture config changed before update.");
                stream.Write(bytes);
            }
            File.Move(lockPath, path, overwrite: true);
        }
        catch
        {
            File.Delete(lockPath);
            throw;
        }
    }

    internal static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path) || Path.IsPathRooted(path) || path.Contains('\\') ||
            path.Split('/').Any(part => part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)) ||
            path.Any(c => c < 32 || c > 126 || c is ':' or '"'))
            throw new InvalidDataException("Unsupported fixture path.");
    }

    internal static void ValidateRef(string reference)
    {
        if (!reference.StartsWith("refs/", StringComparison.Ordinal) || reference.EndsWith('/') ||
            reference.Contains("..", StringComparison.Ordinal) || reference.Contains("@{", StringComparison.Ordinal) ||
            reference.Split('/').Any(part => part.Length == 0 || part.StartsWith('.') || part.EndsWith('.') || part.EndsWith(".lock", StringComparison.Ordinal)) ||
            reference.Any(c => c <= 32 || c >= 127 || "~^:?*[\\".Contains(c)))
            throw new InvalidDataException("Unsupported fixture ref.");
    }

    private static void ValidateId(string id)
    {
        if (id.Length != 40 || id.Any(c => !char.IsAsciiHexDigit(c)) || id != id.ToLowerInvariant())
            throw new InvalidDataException("Expected SHA-1 object id.");
    }

    private static uint ReadUInt(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    private static void WriteUInt(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
    private static void WriteTime(Stream stream, DateTime time)
    {
        var (seconds, nanoseconds) = IndexTime(time);
        WriteUInt(stream, seconds);
        WriteUInt(stream, nanoseconds);
    }

    private static (uint Seconds, uint Nanoseconds) IndexTime(DateTime time)
    {
        var ticks = Math.Max(0, time.Ticks - DateTime.UnixEpoch.Ticks);
        return (unchecked((uint)(ticks / TimeSpan.TicksPerSecond)), (uint)(ticks % TimeSpan.TicksPerSecond * 100));
    }
    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
    }
}

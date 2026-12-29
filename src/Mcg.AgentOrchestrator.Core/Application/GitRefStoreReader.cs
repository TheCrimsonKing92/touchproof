using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;
using ConfigSetting = Mcg.AgentOrchestrator.Infrastructure.GitScanConfigRelevance.Setting;

namespace Mcg.AgentOrchestrator.Core;

internal enum GitRefReadPolicy
{
    GitParity,
    LiteralRef,
}

internal readonly record struct GitConfigProofRelaxation(
    bool AcceptTrustCtimeBoolean, bool AcceptBareForLinkedWorktree);

// One read attempt over a caller-proved metadata location. The caller owns retries and fallback.
internal static class GitRefStoreReader
{
    internal const string PackedRefsFileName = "packed-refs";

    internal static string PackedRefsPath(string commonDirectory) => Path.Combine(commonDirectory, PackedRefsFileName);

    internal static bool IsPackedRefsLocked(string commonDirectory) => Locked(PackedRefsPath(commonDirectory));

    internal static bool TryResolve(string gitDirectory, string commonDirectory, string revision,
        GitRefReadPolicy policy, Func<bool> locationUnchanged, out string objectId,
        GitConfigProofRelaxation configRelaxation = default)
    {
        objectId = string.Empty;
        try
        {
            var gitParity = policy == GitRefReadPolicy.GitParity;
            if (EntryExists(Path.Combine(commonDirectory, "reftable")) ||
                EntryExists(Path.Combine(gitDirectory, "reftable")) ||
                !HasConclusiveWorkTreeConfig(Path.Combine(commonDirectory, "config"), out var idLength,
                    worktreeConfigPath: gitParity ? null : Path.Combine(gitDirectory, "config.worktree"),
                    policy: policy, configRelaxation: configRelaxation) ||
                !TryReadSupportedRefs(commonDirectory, idLength, out var packed)) return false;
            var fullReference = revision == "HEAD" ||
                (gitParity ? IsFullReference(revision) : IsLiteralBranchReference(revision));
            if (gitParity && fullReference && !AlternativesAbsent(gitDirectory, commonDirectory, packed, revision,
                includeBranch: true, includeExact: false)) return false;
            var shorthand = fullReference ? null : revision;
            if (shorthand is not null)
            {
                if (!gitParity || !CanUseBranchShorthand(gitDirectory, commonDirectory, packed, shorthand)) return false;
                revision = "refs/heads/" + shorthand;
            }
            var headPath = Path.Combine(gitDirectory, "HEAD");
            if (Locked(headPath) || IsPackedRefsLocked(commonDirectory) ||
                (File.GetAttributes(headPath) & FileAttributes.ReparsePoint) != 0) return false;
            var head = ReadBranchMetadataLine(headPath);
            string? id;
            if (revision == "HEAD" && ValidId(head, idLength)) id = head;
            else
            {
                var reference = revision;
                if (revision == "HEAD")
                {
                    const string prefix = "ref: ";
                    if (head is null || !head.StartsWith(prefix, StringComparison.Ordinal)) return false;
                    reference = head[prefix.Length..];
                }
                if (!(gitParity ? IsFullReference(reference) : IsLiteralBranchReference(reference)) ||
                    !TryProbeLooseRef(commonDirectory, reference, out var exists, out var refPath) ||
                    Locked(refPath)) return false;
                if (exists)
                {
                    id = ReadBranchMetadataLine(refPath);
                    if (!ValidId(id, idLength) || ReadBranchMetadataLine(refPath) != id) return false;
                }
                else
                {
                    var comparison = gitParity ? RefNameComparison : StringComparison.OrdinalIgnoreCase;
                    var matches = packed.Where(entry => entry.Name.Equals(reference, comparison)).ToArray();
                    if (matches.Length != 1 || matches[0].Name != reference) return false;
                    id = matches[0].Id;
                    // A loose writer takes precedence over the packed value, including malformed content.
                    if (!TryProbeLooseRef(commonDirectory, reference, out exists, out _) || exists) return false;
                }
                if (Locked(refPath)) return false;
            }
            if (!ValidId(id, idLength) || Locked(headPath) ||
                ReadBranchMetadataLine(headPath) != head ||
                !locationUnchanged() ||
                !TryReadSupportedRefs(commonDirectory, idLength, out var reread) || !packed.SequenceEqual(reread) ||
                (gitParity && (shorthand is not null
                    ? !CanUseBranchShorthand(gitDirectory, commonDirectory, packed, shorthand)
                    : !AlternativesAbsent(gitDirectory, commonDirectory, packed, revision,
                        includeBranch: true, includeExact: false)))) return false;
            objectId = id!;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool TryReadSymbolicHead(string gitDirectory, string commonDirectory,
        bool shortName, out string? name, GitConfigProofRelaxation configRelaxation = default)
    {
        name = null;
        if (!TryReadHead(gitDirectory, commonDirectory, out var head, configRelaxation)) return false;
        if (head.Reference is null) return true;
        if (!shortName)
        {
            name = head.Reference;
            return true;
        }

        var branch = head.Reference["refs/heads/".Length..];
        if (!AlternativesAbsent(gitDirectory, commonDirectory, head.Packed, branch, includeBranch: false))
            return false;
        name = branch;
        return true;
    }

    internal static bool TryConfirmUnbornHead(string gitDirectory, string commonDirectory, GitConfigProofRelaxation configRelaxation = default) =>
        TryReadHead(gitDirectory, commonDirectory, out var head, configRelaxation) && head.Reference is not null && !head.TargetExists &&
        AlternativesAbsent(gitDirectory, commonDirectory, head.Packed, "HEAD", includeBranch: true, includeExact: false);

    private readonly record struct Head(List<(string Id, string Name)> Packed,
        string? Reference, bool TargetExists);

    private static bool TryReadHead(string gitDirectory, string commonDirectory, out Head head, GitConfigProofRelaxation configRelaxation = default)
    {
        head = default;
        if (!HasConclusiveWorkTreeConfig(Path.Combine(commonDirectory, "config"), out var idLength, configRelaxation: configRelaxation) ||
            !TryReadSupportedRefs(commonDirectory, idLength, out var packed)) return false;

        var path = Path.Combine(gitDirectory, "HEAD");
        if (Locked(path)) return false;
        var line = ReadBranchMetadataLine(path);
        string? reference = null;
        var exists = false;
        if (!ValidId(line, idLength))
        {
            if (line is null || !line.StartsWith("ref: ", StringComparison.Ordinal)) return false;
            reference = line[5..];
            if (!IsFullBranchRef(reference) || !TryProbeLooseRef(commonDirectory, reference, out exists, out var refPath) ||
                Locked(refPath) || exists && !ValidId(ReadBranchMetadataLine(refPath), idLength)) return false;
            if (!exists)
            {
                var matches = packed.Where(entry => entry.Name.Equals(reference, RefNameComparison)).ToArray();
                if (matches.Length > 1 || matches.Length == 1 && matches[0].Name != reference) return false;
                if (!TryProbeLooseRef(commonDirectory, reference, out var nowLoose, out _) || nowLoose ||
                    !TryReadSupportedRefs(commonDirectory, idLength, out var reread) || !packed.SequenceEqual(reread)) return false;
                exists = matches.Length == 1;
            }
        }
        if (Locked(path) || ReadBranchMetadataLine(path) != line) return false;
        head = new Head(packed, reference, exists);
        return true;
    }

    internal static bool TryReadCurrentBranch(string gitDirectory, out string? branch)
    {
        branch = null;
        var headPath = Path.Combine(gitDirectory, "HEAD");
        // A legacy symlink HEAD points at the branch ref, not a detached object ID.
        if (new FileInfo(headPath).LinkTarget is not null) return false;
        var head = ReadBranchMetadataLine(headPath);
        if (head is null) return false;
        if (IsBranchObjectId(head)) return true;

        const string prefix = "ref: refs/heads/";
        if (!head.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var nameSuffix = head[prefix.Length..];
        if (!IsBranchRefName(nameSuffix)) return false;

        // Git follows symbolic refs. Let it resolve chains rather than returning their first name.
        var commonDirectory = gitDirectory;
        var commonPath = Path.Combine(gitDirectory, "commondir");
        if (File.Exists(commonPath))
        {
            var common = ReadBranchMetadataLine(commonPath);
            if (common is null) return false;
            commonDirectory = Path.GetFullPath(common, gitDirectory);
            if (!Directory.Exists(commonDirectory)) return false;
        }
        var refPath = Path.Combine(commonDirectory, "refs", "heads", nameSuffix);
        if (Directory.Exists(refPath)) return false;
        if (File.Exists(refPath))
        {
            if (new FileInfo(refPath).LinkTarget is not null) return false;
            var reference = ReadBranchMetadataLine(refPath);
            if (reference is null || !IsBranchObjectId(reference)) return false;
        }

        // A missing loose ref is ordinary for both packed refs and unborn branches.
        branch = nameSuffix;
        return true;
    }

    internal static bool TryReadSupportedRefs(string commonDirectory, int idLength, out List<(string Id, string Name)> packed)
    {
        packed = [];
        return !IsPackedRefsLocked(commonDirectory) &&
            !EntryExists(Path.Combine(commonDirectory, "refs", "replace")) &&
            TryReadPackedRefs(commonDirectory, out packed) && packed.All(entry => ValidId(entry.Id, idLength) &&
                !entry.Name.StartsWith("refs/replace/", OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    private static bool CanUseBranchShorthand(string gitDirectory, string commonDirectory,
        List<(string Id, string Name)> packed, string name)
        => IsFullBranchRef("refs/heads/" + name) && !name.All(Uri.IsHexDigit) &&
            AlternativesAbsent(gitDirectory, commonDirectory, packed, name, includeBranch: false);

    internal static bool AlternativesAbsent(string gitDirectory, string commonDirectory,
        List<(string Id, string Name)> packed, string name, bool includeBranch, bool includeExact = true)
    {
        // Git's DWIM precedence includes pseudo refs, tags and remote refs. A branch
        // shorthand is safe only when every competing name is absent in both stores.
        var alternatives = new List<string> { "refs/" + name, "refs/tags/" + name,
            "refs/remotes/" + name, "refs/remotes/" + name + "/HEAD" };
        if (includeExact) alternatives.Add(name);
        if (includeBranch) alternatives.Add("refs/heads/" + name);
        foreach (var alternative in alternatives)
        {
            if (!TryProbeLooseRef(commonDirectory, alternative, out var exists, out var path) || exists || Locked(path) ||
                packed.Any(entry => entry.Name.Equals(alternative, RefNameComparison))) return false;
            if (gitDirectory != commonDirectory &&
                (!TryProbeLooseRef(gitDirectory, alternative, out exists, out path) || exists || Locked(path)))
                return false;
        }
        return true;
    }

    internal static bool TryReadPackedRefs(string commonDirectory, out List<(string Id, string Name)> entries)
    {
        entries = new();
        var packedPath = PackedRefsPath(commonDirectory);
        if (EntryExists(packedPath))
        {
            if ((File.GetAttributes(packedPath) & FileAttributes.ReparsePoint) != 0) return false;
            using var stream = File.OpenRead(packedPath);
            const int limit = 1024 * 1024;
            var length = stream.Length;
            if (length is <= 0 or > limit) return false;
            var bytes = new byte[(int)length + 1];
            var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (count != length || bytes[count - 1] != '\n') return false;
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes, 0, count); }
            catch (DecoderFallbackException) { return false; }
            if (text.Contains('\0') || text.Contains('\r')) return false;
            var lines = text.Split('\n');
            if (!lines[0].StartsWith("# pack-refs with:", StringComparison.Ordinal)) return false;
            var sorted = lines[0].Split(' ').Contains("sorted");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var peelLength = 0;
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (i == lines.Length - 1 && line.Length == 0) continue;
                if (line.StartsWith('^'))
                {
                    if (line.Length != peelLength + 1 || peelLength == 0 || !IsBranchObjectId(line[1..])) return false;
                    peelLength = 0;
                    continue;
                }
                var separator = line.IndexOf(' ');
                if (separator < 0 || !IsBranchObjectId(line[..separator])) return false;
                var name = line[(separator + 1)..];
                if (!name.StartsWith("refs/", StringComparison.Ordinal) || !IsBranchRefName(name) || !names.Add(name) ||
                    sorted && entries.Count > 0 && string.CompareOrdinal(entries[^1].Name, name) >= 0) return false;
                entries.Add((line[..separator], name));
                peelLength = separator;
            }
        }
        return true;
    }

    internal static bool HasDescribeObjectSuffix(string branch)
    {
        var suffixStart = branch.Length;
        while (suffixStart > 0 && Uri.IsHexDigit(branch[suffixStart - 1])) suffixStart--;
        return suffixStart < branch.Length && suffixStart >= 2 &&
            branch[suffixStart - 2] == '-' && branch[suffixStart - 1] == 'g';
    }

    internal static bool IsAmbiguousWindowsRefComponent(string component)
    {
        if (component != component.TrimEnd(' ', '.')) return true;
        var stem = component.Split('.')[0];
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Length == 4 && stem[3] is >= '1' and <= '9' &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool TryProbeLooseRef(string commonDirectory, string candidate, out bool exists, out string path)
    {
        exists = false;
        path = Path.Combine(commonDirectory, candidate.Replace('/', Path.DirectorySeparatorChar));
        var current = commonDirectory;
        var components = candidate.Split('/');
        for (var i = 0; i < components.Length; i++)
        {
            var next = Path.Combine(current, components[i]);
            // Also decline case aliases in Windows directories with case sensitivity enabled.
            if (OperatingSystem.IsWindows())
            {
                var inspected = 0;
                foreach (var child in Directory.EnumerateFileSystemEntries(current))
                {
                    var name = Path.GetFileName(child);
                    if (++inspected > 4096 || name.Equals(components[i], StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals(components[i], StringComparison.Ordinal)) return false;
                }
            }
            if (!EntryExists(next)) return true;
            var attributes = File.GetAttributes(next);
            if (i == components.Length - 1)
            {
                exists = true;
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
            }
            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0) return false;
            current = next;
        }
        return false;
    }

    internal static bool HasConclusiveWorkTreeConfig(string path, out int objectIdLength,
        bool allowIdentityConfiguration = true, string? worktreeConfigPath = null,
        GitRefReadPolicy policy = GitRefReadPolicy.GitParity, GitConfigProofRelaxation configRelaxation = default)
    {
        objectIdLength = 40;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        using var stream = File.OpenRead(path);
        var bytes = new byte[65537];
        var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (count > 65536) return false;
        var text = new UTF8Encoding(false, true).GetString(bytes, 0, count);
        if (text.Contains('\0') || !GitScanConfigRelevance.TryReadAssignments(text, out var assignments, out _))
            return false;

        var repositoryFormatVersion = "0";
        var hasObjectFormat = false;
        var worktreeConfigEnabled = false;
        foreach (var assignment in assignments)
        {
            if (!allowIdentityConfiguration && assignment.Section == "user") return false;
            if (assignment.Kind == ConfigSetting.Irrelevant ||
                (policy == GitRefReadPolicy.LiteralRef && assignment.Kind is not
                    (ConfigSetting.RepositoryFormatVersion or ConfigSetting.ObjectFormat or
                    ConfigSetting.WorktreeConfig or ConfigSetting.UnknownExtension))) continue;
            if (!assignment.TryParseValue(out var value)) return false;
            var boolean = GitScanConfigRelevance.ParseBoolean(value);
            switch (assignment.Kind)
            {
                case ConfigSetting.RepositoryFormatVersion when value is "0" or "1":
                    repositoryFormatVersion = value;
                    break;
                case ConfigSetting.Bare when string.Equals(value, "false", StringComparison.OrdinalIgnoreCase): break;
                case ConfigSetting.Bare when configRelaxation.AcceptBareForLinkedWorktree && boolean == true: break;
                case ConfigSetting.Unmodeled when configRelaxation.AcceptTrustCtimeBoolean && boolean.HasValue &&
                    assignment.Section == "core" && assignment.Key.Equals("trustctime", StringComparison.OrdinalIgnoreCase):
                    break;
                case ConfigSetting.FileMode or ConfigSetting.IgnoreCase or ConfigSetting.Boolean
                    when value is not null && boolean.HasValue: break;
                case ConfigSetting.AutoCrlf when value is not null && (boolean.HasValue || value == "input"): break;
                case ConfigSetting.LogAllRefUpdates when value is not null && (boolean.HasValue ||
                    value.Equals("always", StringComparison.OrdinalIgnoreCase)): break;
                case ConfigSetting.ObjectFormat when value is "sha1" or "sha256":
                    hasObjectFormat = true;
                    objectIdLength = value == "sha256" ? 64 : 40;
                    break;
                case ConfigSetting.WorktreeConfig when boolean.HasValue:
                    worktreeConfigEnabled = boolean.Value;
                    break;
                case ConfigSetting.Command or ConfigSetting.Text when value is not null: break;
                default: return false;
            }
        }
        if (hasObjectFormat && repositoryFormatVersion != "1") return false;
        return !worktreeConfigEnabled || worktreeConfigPath is null ||
            !EntryExists(worktreeConfigPath) ||
            HasConclusiveWorkTreeConfig(worktreeConfigPath, out _, allowIdentityConfiguration, policy: policy,
                configRelaxation: configRelaxation with { AcceptBareForLinkedWorktree = false });
    }

    // Subsections are opaque to these readers, but their quotes and escapes determine where the header ends.
    internal static bool TryParseConfigSection(string line, out string section, out bool hasSubsection)
    {
        section = "";
        hasSubsection = false;
        if (line.Length == 0 || line[0] != '[') return false;
        var end = 1;
        while (end < line.Length && (char.IsAsciiLetterOrDigit(line[end]) || line[end] == '-')) end++;
        if (end == 1 || end == line.Length) return false;
        var sectionName = line[1..end];

        if (line[end] is ' ' or '\t')
        {
            hasSubsection = true;
            while (end < line.Length && line[end] is ' ' or '\t') end++;
            if (end == line.Length || line[end++] != '"') return false;

            while (end < line.Length && line[end] != '"')
            {
                // Git consumes the character after a backslash literally in a subsection.
                if (line[end++] == '\\') end++;
            }
            if (end >= line.Length) return false;
            end++;
        }

        if (end == line.Length || line[end++] != ']') return false;
        while (end < line.Length && line[end] is ' ' or '\t') end++;
        if (end < line.Length && line[end] is not ('#' or ';')) return false;
        section = sectionName.ToLowerInvariant();
        return true;
    }

    internal static string? ReadBranchMetadataLine(string path)
    {
        // Bound malformed files; larger or unsupported representations use the git fallback.
        using var stream = File.OpenRead(path);
        Span<byte> bytes = stackalloc byte[4097];
        var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (count > 4096) return null;
        var line = new UTF8Encoding(false, true).GetString(bytes[..count]);
        if (line.EndsWith("\r\n", StringComparison.Ordinal)) line = line[..^2];
        else if (line.EndsWith('\n')) line = line[..^1];
        return line.Length == 0 || line[0] == '\uFEFF' || line.IndexOfAny(['\r', '\n']) >= 0 ? null : line;
    }

    internal static bool IsBranchObjectId(string line) =>
        line.Length is 40 or 64 && line.All(Uri.IsHexDigit);

    internal static bool IsBranchRefName(string name)
    {
        if (name.Length == 0 || name == "@" || name.StartsWith('/') || name.EndsWith('/') || name.EndsWith('.') ||
            char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]) ||
            name.Contains("//", StringComparison.Ordinal) || name.Contains("..", StringComparison.Ordinal) ||
            name.Contains("@{", StringComparison.Ordinal) ||
            name.Any(c => c <= ' ' || c == '\u007f' || "~^:?*[\\".Contains(c)))
            return false;
        return name.Split('/').All(part => !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));
    }

    internal static bool EntryExists(string path)
    {
        // Attributes preserves access/I/O failures while returning -1 for ordinary absence.
        var entry = new FileInfo(path);
        if (entry.Attributes != (FileAttributes)(-1)) return true;
        if (OperatingSystem.IsWindows())
        {
            // Windows also folds ERROR_NOT_READY into -1. Query the volume root with the
            // throwing API so an unavailable volume remains an I/O failure, not absence.
            try { _ = File.GetAttributes(Path.GetPathRoot(entry.FullName)!); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return false;
    }

    // Keep non-ASCII lookup names on Git's revision path without rejecting them in shared ref metadata.
    private static bool IsFullBranchRef(string revision)
    {
        const string prefix = "refs/heads/";
        if (!revision.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var branch = revision[prefix.Length..];
        return IsBranchRefName(branch) && branch.All(char.IsAscii) && !HasDescribeObjectSuffix(branch) &&
            (!OperatingSystem.IsWindows() || !branch.Split('/').Any(IsAmbiguousWindowsRefComponent));
    }

    internal static bool IsFullReference(string revision)
        // These namespaces live in the common store, including for linked worktrees.
        // Worktree-private ref namespaces need their own location proof and stay with Git.
        => (revision.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            revision.StartsWith("refs/tags/", StringComparison.Ordinal)) && IsBranchRefName(revision) &&
            revision.All(char.IsAscii) && !HasDescribeObjectSuffix(revision) &&
            (!OperatingSystem.IsWindows() || !revision.Split('/').Any(IsAmbiguousWindowsRefComponent));

    private static bool IsLiteralBranchReference(string reference) =>
        reference.StartsWith("refs/heads/", StringComparison.Ordinal) && IsBranchRefName(reference) &&
        !reference.Split('/').Any(IsAmbiguousWindowsRefComponent);

    private static StringComparison RefNameComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool Locked(string path) => EntryExists(path + ".lock");

    // The existing syntax guard accepts either hash length and uppercase. Positive answers also
    // require the repository's declared format and git's canonical lowercase ref representation.
    internal static bool ValidId(string? id, int length)
        => id is not null && IsBranchObjectId(id) && id.Length == length && !id.Any(char.IsAsciiLetterUpper) &&
            id.Any(character => character != '0');
}

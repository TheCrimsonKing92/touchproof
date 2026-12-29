using System.Collections.Immutable;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class LinearCommitPairReader
{
    private const int MaximumCommitBytes = 1_048_576;

    internal const int MaximumLinearCommits = 16;

    // The memo excludes history overrides. Keep the walk within the object store's SHA-1 format.
    internal static bool TryProveLinearRange(string commonDirectory, string baseline, string candidate, out int commitCount)
    {
        commitCount = 0;
        if (baseline.Length != 40 || candidate.Length != 40 ||
            !baseline.All(IsLowerHex) || !candidate.All(IsLowerHex)) return false;

        GitObjectStoreReader? reader = null;
        var current = candidate;
        var count = 0;
        try
        {
            while (current != baseline)
            {
                if (count == MaximumLinearCommits || !TryReadCommit(current, out var parents) ||
                    parents is not [var parent]) return false;
                current = parent;
                count++;
            }

            // Even an empty range requires a readable baseline, which may be a root or merge.
            if (!TryReadCommit(baseline, out _)) return false;
            commitCount = count;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException or OverflowException)
        {
            return false;
        }

        bool TryReadCommit(string id, out ImmutableArray<string> parents)
        {
            if (TryReadParents(commonDirectory, id, out parents)) return true;
            reader ??= new GitObjectStoreReader(commonDirectory);
            return TryParseCommitHeaders(reader.ReadCommit(id), id.Length, out parents);
        }
    }

    private static bool IsLowerHex(char character) => character is >= '0' and <= '9' or >= 'a' and <= 'f';

    internal static bool TryReadParents(string commonDirectory, string candidate, out ImmutableArray<string> parents)
    {
        parents = [];
        var idLength = candidate.Length;
        if (idLength is not (40 or 64) || !candidate.All(IsLowerHex))
            return false;

        byte[] contents;
        try
        {
            var objects = Path.Combine(commonDirectory, "objects");
            if (!File.Exists(Path.Combine(objects, candidate[..2], candidate[2..])) ||
                !GitRefFileResolver.TryReadLooseObjectInStore(objects, candidate, "commit", MaximumCommitBytes, out contents))
                return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }

        return TryParseCommitHeaders(contents, idLength, out parents);
    }

    private static bool TryParseCommitHeaders(ReadOnlySpan<byte> headers, int idLength, out ImmutableArray<string> parents)
    {
        parents = [];
        if (!TryReadIdLine(ref headers, "tree "u8, idLength, out _)) return false;
        var parsed = ImmutableArray.CreateBuilder<string>();
        while (headers.StartsWith("parent "u8))
        {
            if (!TryReadIdLine(ref headers, "parent "u8, idLength, out var parent)) return false;
            parsed.Add(parent);
        }

        var authorEnd = headers.IndexOf((byte)'\n');
        if (authorEnd < 0 || !headers.StartsWith("author "u8)) return false;
        headers = headers[(authorEnd + 1)..];
        if (!headers.StartsWith("committer "u8) || headers.IndexOf("\n\n"u8) < 0) return false;
        parents = parsed.ToImmutable();
        return true;
    }

    private static bool TryReadIdLine(ref ReadOnlySpan<byte> headers, ReadOnlySpan<byte> prefix, int idLength, out string id)
    {
        id = string.Empty;
        var end = prefix.Length + idLength;
        if (headers.Length <= end || headers[end] != (byte)'\n' || !headers.StartsWith(prefix)) return false;
        var bytes = headers[prefix.Length..end];
        foreach (var character in bytes)
        {
            if (character is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')) return false;
        }
        id = Encoding.ASCII.GetString(bytes);
        headers = headers[(end + 1)..];
        return true;
    }
}

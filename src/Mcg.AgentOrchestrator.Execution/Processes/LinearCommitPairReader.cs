using System.Collections.Immutable;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class LinearCommitPairReader
{
    private const int MaximumCommitBytes = 1_048_576;

    // The caller has checked the repository's object format and excluded history overrides.
    // In an intact repository the parent exists, even if packed. This proof reads only the candidate.
    internal static bool IsSingleParentEdge(string commonDirectory, string baseline, string candidate) =>
        TryReadParents(commonDirectory, candidate, out var parents) && parents is [var parent] && parent == baseline;

    internal static bool TryReadParents(string commonDirectory, string candidate, out ImmutableArray<string> parents)
    {
        parents = [];
        var idLength = candidate.Length;
        if (idLength is not (40 or 64) || !candidate.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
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

        ReadOnlySpan<byte> headers = contents;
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

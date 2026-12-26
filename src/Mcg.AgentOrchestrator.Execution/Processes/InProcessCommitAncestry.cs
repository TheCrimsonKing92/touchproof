using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class InProcessCommitAncestry
{
    internal const int VisitLimit = 10_000;

    internal enum Decline
    {
        ObjectNotFound,
        BudgetExceeded,
        ShallowOrGrafted,
        ReplaceRefs,
        EnvironmentOverride,
        AmbiguousMergeBase,
        UnsupportedObjectFormat
    }

    private static readonly long[] Declines = new long[Enum.GetValues<Decline>().Length];

    internal static void Record(Decline reason) => Interlocked.Increment(ref Declines[(int)reason]);

    internal static string FormatCounters() => string.Join(" ", Enum.GetValues<Decline>().Select(reason =>
        $"ancestry_decline_{reason}={Interlocked.Read(ref Declines[(int)reason])}"));

    internal static Decline? CheckHistory(string common, bool checkMetadata = false)
    {
        bool Exists(string path) => checkMetadata ? GitRevisionReader.WorkTreeMetadataEntryExists(path) : Path.Exists(path);
        if (Exists(Path.Combine(common, "shallow")) || Exists(Path.Combine(common, "info", "grafts")))
            return Decline.ShallowOrGrafted;
        if (Exists(Path.Combine(common, "refs", "replace")))
            return Decline.ReplaceRefs;
        return EnvironmentOverride();
    }

    internal static Decline? EnvironmentOverride()
    {
        if (Environment.GetEnvironmentVariable("GIT_REPLACE_REF_BASE") is not null ||
            Environment.GetEnvironmentVariable("GIT_NO_REPLACE_OBJECTS") is not null ||
            Environment.GetEnvironmentVariable("GIT_GRAFT_FILE") is not null)
            return Decline.EnvironmentOverride;
        return null;
    }

    internal static Decline? IsAncestor(string common, string ancestor, string descendant, out bool answer,
        int budget = VisitLimit)
    {
        var reason = Query(common, ancestor, descendant, budget, ancestryOnly: true, out var result);
        answer = result is not null;
        return reason;
    }

    internal static Decline? MergeBase(string common, string left, string right, out string? answer,
        int budget = VisitLimit) => Query(common, left, right, budget, ancestryOnly: false, out answer);

    internal static Decline? CheckRefStorage(string common)
    {
        if (GitRevisionReader.WorkTreeMetadataEntryExists(Path.Combine(common, "reftable")) ||
            GitRefStoreReader.IsPackedRefsLocked(common) ||
            !GitRefStoreReader.TryReadPackedRefs(common, out var refs))
            return Decline.UnsupportedObjectFormat;
        return refs.Any(entry => entry.Name.StartsWith("refs/replace/", StringComparison.Ordinal))
            ? Decline.ReplaceRefs : null;
    }

    private static Decline? Query(string common, string left, string right, int budget, bool ancestryOnly,
        out string? answer)
    {
        answer = null;
        if (CheckHistory(common) is { } reason) return reason;
        if (!IsId(left) || !IsId(right)) return Decline.UnsupportedObjectFormat;
        try
        {
            if (CheckRefStorage(common) is { } storage) return storage;

            var reader = new GitObjectStoreReader(common);
            var parents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            Decline? Load(string id)
            {
                if (parents.ContainsKey(id)) return null;
                if (parents.Count >= budget) return Decline.BudgetExceeded;
                parents.Add(id, ParseParents(reader.ReadCommit(id)));
                return null;
            }

            if ((Load(left) ?? Load(right)) is { } failure) return failure;
            if (left == right)
            {
                answer = left;
                return null;
            }

            // Each side visits a vertex once. The object cache charges the shared budget once across both sides.
            var fromRight = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            pending.Push(right);
            while (pending.TryPop(out var id))
            {
                if (!fromRight.Add(id)) continue;
                if (Load(id) is { } missing) return missing;
                // Once left is reachable, every other common ancestor is its ancestor.
                if (id == left)
                {
                    answer = left;
                    return null;
                }
                foreach (var parent in parents[id]) pending.Push(parent);
            }
            if (ancestryOnly) return null;

            var fromLeft = new HashSet<string>(StringComparer.Ordinal);
            pending.Push(left);
            while (pending.TryPop(out var leftId))
            {
                if (!fromLeft.Add(leftId)) continue;
                if (Load(leftId) is { } missing) return missing;
                foreach (var parent in parents[leftId]) pending.Push(parent);
            }

            // Common ancestors are closed under parenthood. Every redundant base is therefore
            // an immediate parent of another common commit, regardless of commit dates.
            fromLeft.IntersectWith(fromRight);
            var best = new HashSet<string>(fromLeft, StringComparer.Ordinal);
            foreach (var candidate in fromLeft) best.ExceptWith(parents[candidate]);
            if (best.Count > 1) return Decline.AmbiguousMergeBase;
            answer = best.SingleOrDefault();
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException)
        {
            return Decline.UnsupportedObjectFormat;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Decline.ObjectNotFound;
        }
    }

    private static bool IsId(string id) => id.Length == 40 &&
        id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static List<string> ParseParents(byte[] commit)
    {
        ReadOnlySpan<byte> data = commit;
        var end = data.IndexOf("\n\n"u8);
        if (end < 0) throw new InvalidDataException();
        var headers = Encoding.ASCII.GetString(data[..end]).Split('\n');
        if (!headers[0].StartsWith("tree ", StringComparison.Ordinal) || !IsId(headers[0][5..]))
            throw new InvalidDataException();
        var parents = new List<string>();
        var index = 1;
        while (index < headers.Length && headers[index].StartsWith("parent ", StringComparison.Ordinal))
        {
            var parent = headers[index++][7..];
            if (!IsId(parent)) throw new InvalidDataException();
            parents.Add(parent);
        }
        if (index + 1 >= headers.Length || !headers[index].StartsWith("author ", StringComparison.Ordinal) ||
            !headers[index + 1].StartsWith("committer ", StringComparison.Ordinal))
            throw new InvalidDataException();
        return parents;
    }
}

using System.Text;

internal static class InProcessGitHistoryReadForms
{
    private const int MaxCommits = 4096;

    internal static bool IsParentsLimited(IReadOnlyList<string> args) =>
        args is ["rev-list", "--parents", "-n", "1", var revision] && IsRevision(revision);

    internal static bool TryPlanParents(FixtureRepositoryWriter writer, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> config, out Action? action, out string output, out int exit) =>
        InProcessGitRankedRemainderForms.TryPlan(writer, ["rev-list", "--parents", "-1", args[^1]], config,
            out action, out output, out _, out exit);

    internal static bool MatchesLog(IReadOnlyList<string> args) =>
        TryReadLogArguments(args, out _, out _, out _);

    internal static bool TryReadLog(FixtureRepositoryWriter writer, IReadOnlyList<string> args, out string output)
    {
        output = "";
        if (!TryReadLogArguments(args, out var revision, out var limit, out var format) ||
            Path.Exists(Path.Combine(writer.Root, revision)) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "objects/info/commit-graph")) ||
            Path.Exists(Path.Combine(writer.CommonDirectory, "objects/info/commit-graphs")) ||
            !InProcessGitFunnel.TryReadFixtureRevision(writer, revision, out var id)) return false;

        var text = new StringBuilder();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var relative = $"objects/{id[..2]}/{id[2..]}";
            if (!visited.Add(id) || visited.Count > MaxCommits ||
                !InProcessGitFunnel.SafeFileLocation(writer.CommonDirectory, relative)) return false;
            var bytes = writer.ReadObject(id, "commit");
            if (bytes.Any(c => c != '\n' && (c < 32 || c > 126))) return false;
            var raw = Encoding.ASCII.GetString(bytes);
            var separator = raw.IndexOf("\n\n", StringComparison.Ordinal);
            if (separator < 0) return false;
            var headers = raw[..separator].Split('\n');
            if (headers.Length < 3 || !limit && headers.Length > 4 ||
                !headers[0].StartsWith("tree ", StringComparison.Ordinal) ||
                !IsObjectId(headers[0][5..]) ||
                !TryReadIdentity(headers[^2], "author ", out var author) ||
                !TryReadIdentity(headers[^1], "committer ", out var committer)) return false;
            var parent = "";
            foreach (var header in headers[1..^2])
            {
                if (!header.StartsWith("parent ", StringComparison.Ordinal)) return false;
                parent = header[7..];
                if (!IsObjectId(parent)) return false;
                if (limit)
                {
                    var parentPath = $"objects/{parent[..2]}/{parent[2..]}";
                    if (!InProcessGitFunnel.SafeFileLocation(writer.CommonDirectory, parentPath)) return false;
                    writer.ReadObject(parent, "commit");
                }
            }

            var message = raw[(separator + 2)..];
            var lines = message.Split('\n');
            var subjectLines = lines.SkipWhile(string.IsNullOrWhiteSpace).TakeWhile(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            var bodyLines = lines.SkipWhile(string.IsNullOrWhiteSpace).Skip(subjectLines.Length)
                .SkipWhile(string.IsNullOrWhiteSpace);
            AppendFormat(text, format, string.Join(' ', subjectLines.Select(line => line.TrimEnd())),
                string.Join('\n', bodyLines), message, author, committer);
            text.Append('\n');
            if (limit || parent.Length == 0) break;
            id = parent;
        }
        output = text.ToString();
        return true;
    }

    private static bool IsRevision(string value) => value.Length > 0 && !value.StartsWith('-');
    private static bool IsObjectId(string value) => value.Length == 40 && value.All(char.IsAsciiHexDigitLower);

    private static bool TryReadLogArguments(IReadOnlyList<string> args, out string revision,
        out bool limit, out string format)
    {
        (revision, limit, format) = args switch
        {
            ["log", var pretty] => ("HEAD", false, pretty),
            ["log", "-1", var pretty] => ("HEAD", true, pretty),
            ["log", var rev, var pretty] when IsRevision(rev) => (rev, false, pretty),
            ["log", var rev, "-1", var pretty] when IsRevision(rev) => (rev, true, pretty),
            ["log", "-1", var rev, var pretty] when IsRevision(rev) => (rev, true, pretty),
            _ => ("", false, "")
        };
        if (!format.StartsWith("--format=", StringComparison.Ordinal)) return false;
        format = format[9..];
        // Git treats recognized % placeholders as tformat, adding a final line
        // terminator. Leave other pretty formats and directives to Git.
        if (!format.Contains('%')) return false;
        for (var index = 0; index < format.Length; index++)
        {
            if (format[index] is < ' ' or > '~') return false;
            if (format[index] != '%') continue;
            if (++index == format.Length) return false;
            if (format[index] is 's' or 'b' or 'B' or '%') continue;
            if (index + 1 == format.Length || format.Substring(index, 2) is not ("an" or "ae" or "ct" or "at"))
                return false;
            index++;
        }
        return true;
    }

    private static bool TryReadIdentity(string header, string prefix, out (string Name, string Email, string Time) identity)
    {
        identity = default;
        if (!header.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var start = header.IndexOf(" <", StringComparison.Ordinal);
        var end = header.IndexOf("> ", StringComparison.Ordinal);
        if (start <= prefix.Length || end <= start + 2) return false;
        var date = header[(end + 2)..].Split(' ');
        if (date is not [var timestamp, var zone] || timestamp.Length == 0 || !timestamp.All(char.IsAsciiDigit) ||
            timestamp.Length > 10 || timestamp.Length > 1 && timestamp[0] == '0' ||
            zone.Length != 5 || zone[0] is not ('+' or '-') || !zone[1..].All(char.IsAsciiDigit)) return false;
        var name = header[prefix.Length..start];
        var email = header[(start + 2)..end];
        if (name != name.Trim() || email != email.Trim() || (name + email).IndexOfAny(['<', '>']) >= 0) return false;
        identity = (name, email, timestamp);
        return true;
    }

    private static void AppendFormat(StringBuilder text, string format, string subject, string body, string message,
        (string Name, string Email, string Time) author, (string Name, string Email, string Time) committer)
    {
        for (var index = 0; index < format.Length; index++)
        {
            if (format[index] != '%')
            {
                text.Append(format[index]);
                continue;
            }
            text.Append(format[++index] switch
            {
                's' => subject,
                'b' => body,
                'B' => message,
                'a' => format[++index] switch { 'n' => author.Name, 'e' => author.Email, _ => author.Time },
                'c' => format[++index] == 't' ? committer.Time : throw new InvalidDataException(),
                _ => "%"
            });
        }
    }
}

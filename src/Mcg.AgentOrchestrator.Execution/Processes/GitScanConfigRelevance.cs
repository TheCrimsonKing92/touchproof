using System.Diagnostics.CodeAnalysis;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Shared relevance for worktree scans, digest conversion and ref discovery. Settings
// validated during Git startup also matter: a fast path must not accept what Git rejects.
internal static class GitScanConfigRelevance
{
    internal enum Setting
    {
        Irrelevant,
        Unmodeled,
        Include,
        FileMode,
        IgnoreCase,
        Bare,
        AutoCrlf,
        Boolean,
        LogAllRefUpdates,
        RepositoryFormatVersion,
        ObjectFormat,
        WorktreeConfig,
        UnknownExtension,
        Command,
        Text,
        LegacyCorePath,
    }

    // Documentation paths below refer to Git's Documentation/config directory
    // (https://git-scm.com/docs/git-config). Section and key are case-insensitive;
    // the subsection's presence is significant, but none of these rules needs its text.
    internal static Setting Classify(string section, bool hasSubsection, string key) =>
        (section.ToLowerInvariant(), hasSubsection, key.ToLowerInvariant()) switch
        {
            // git-config, "Includes".
            ("include", false, _) or ("includeif", true, _) => Setting.Include,

            // index.adoc and status.adoc. Include future keys in these sections.
            ("index" or "status", false, _) => Setting.Unmodeled,

            // extensions.adoc. Include future keys in this section.
            ("extensions", false, "objectformat") => Setting.ObjectFormat,
            ("extensions", false, "worktreeconfig") => Setting.WorktreeConfig,
            ("extensions", false, _) => Setting.UnknownExtension,

            // core.adoc.
            ("core", false, "filemode") => Setting.FileMode,
            ("core", false, "ignorecase") => Setting.IgnoreCase,
            ("core", false, "bare") => Setting.Bare,
            ("core", false, "autocrlf") => Setting.AutoCrlf,
            ("core", false, "symlinks") => Setting.Boolean,
            ("core", false, "logallrefupdates") => Setting.LogAllRefUpdates,
            ("core", false, "repositoryformatversion") => Setting.RepositoryFormatVersion,
            ("core", false, "editor" or "pager" or "sshcommand") => Setting.Command,
            ("core", false, "excludesfile" or "attributesfile") => Setting.LegacyCorePath,
            ("core", false, "precomposeunicode" or "protectntfs" or "protecthfs" or "checkstat" or
                "trustctime" or "untrackedcache" or "fsmonitor" or "fsmonitorhookversion" or "splitindex" or
                "worktree" or "ignorestat" or "quotepath" or "eol" or "safecrlf" or "sparsecheckout" or
                "sparsecheckoutcone" or "checkroundtripencoding" or "usereplacerefs" or "abbrev" or
                "compression" or "loosecompression" or "hookspath" or "askpass" or "commentchar" or
                "commentstring" or "whitespace" or "fsync" or "fsyncmethod" or "fsyncobjectfiles" or
                "createobject" or "hidedotfiles" or "unsetenvvars") => Setting.Unmodeled,
            // core.adoc (core.warnAmbiguousRefs). Git validates this boolean during startup.
            ("core", false, "warnambiguousrefs") => Setting.Unmodeled,

            // Git for Windows FAQ, "Long paths", and compat/mingw.c::mingw_core_config (fscache).
            ("core", false, "longpaths" or "fscache") => Setting.Boolean,

            // feature.adoc, sparse.adoc, attr.adoc, diff.adoc and submodule.adoc.
            ("feature", false, "manyfiles") or ("sparse", false, "expectfilesoutsideofpatterns") or
            ("attr", false, "tree") or
            ("diff", false, "renames" or "renamelimit" or "ignoresubmodules" or "submodule" or "algorithm") or
            ("submodule", true, "ignore") => Setting.Unmodeled,

            // gitattributes, "filter". The attribute guard proves no active conversion driver.
            ("filter", true, "clean" or "process") => Setting.Text,

            // advice.adoc, color.adoc and pager.adoc. Git validates these at startup.
            ("advice", false, _) or ("color", false, "ui" or "pager" or "advice") or
            ("pager", false, "color") => Setting.Unmodeled,

            // pack.adoc. Git validates these at startup.
            ("pack", false, "packsizelimit" or "compression") => Setting.Unmodeled,

            // Git's repo-settings.c (prepare_repo_settings) validates these even for rev-parse.
            // core.adoc.
            ("core", false, "commitgraph" or "multipackindex" or "maxtreedepth" or
                "deltabasecachelimit" or "packedgitwindowsize" or "packedgitlimit") => Setting.Unmodeled,
            // feature.adoc, fetch.adoc and gc.adoc.
            ("feature", false, "experimental") or ("fetch", false, "negotiationalgorithm" or "writecommitgraph") or
            ("gc", false, "writecommitgraph") => Setting.Unmodeled,
            // commitgraph.adoc and pack.adoc.
            ("commitgraph", false, "generationversion" or "readchangedpaths" or "changedpathsversion") or
            ("pack", false, "usesparse" or "readreverseindex" or "usebitmapboundarytraversal" or "usepathwalk")
                => Setting.Unmodeled,

            // remote.adoc, user.adoc and branch.adoc. Ref lookup can depend on these,
            // or Git can reject them during configuration load.
            ("remote", true, "promisor" or "partialclonefilter") or
            ("user", false, "useconfigonly") or ("branch", false, "autosetupmerge" or "autosetuprebase")
                => Setting.Unmodeled,
            ("user" or "author" or "committer", false, "name" or "email") or
            ("branch", false, "sort") => Setting.Text,
            _ => Setting.Irrelevant,
        };

    internal readonly record struct Assignment(string Section, string Key, Setting Kind, string? RawValue, bool Continued)
    {
        internal string Name => $"{Section}.{Key}";

        internal bool TryParseValue(out string? value)
        {
            value = null;
            if (Continued) return false;
            if (RawValue is null) return true;
            if (!GitConfigValueParser.TryParse(RawValue, out var decoded)) return false;
            value = decoded;
            return true;
        }
    }

    internal static bool? ParseBoolean(string? value) => value?.ToLowerInvariant() switch
    {
        null or "1" or "true" or "yes" or "on" => true,
        "" or "0" or "false" or "no" or "off" => false,
        _ => null,
    };

    internal static bool TryReadAssignments(string text, out List<Assignment> assignments,
        [NotNullWhen(false)] out string? error)
    {
        assignments = [];
        error = null;
        var section = "";
        var hasSubsection = false;
        var lines = (text.StartsWith('\uFEFF') ? text[1..] : text).Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = TrimCarriageReturn(lines[index]).TrimStart(' ', '\t');
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[')
            {
                if (HasControlCharacter(line) ||
                    !GitRevisionReader.TryParseConfigSection(line, out section, out hasSubsection))
                {
                    error = "unsupported config section";
                    return false;
                }
                continue;
            }

            var equals = line.IndexOf('=');
            var key = (equals < 0 ? line : line[..equals]).TrimEnd(' ', '\t');
            if (section.Length == 0 || key.Length == 0 || !char.IsAsciiLetter(key[0]) ||
                !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                error = "unsupported config assignment";
                return false;
            }

            key = key.ToLowerInvariant();
            var kind = Classify(section, hasSubsection, key);
            string? rawValue = null;
            var continued = false;
            if (equals >= 0)
            {
                var value = line.AsSpan(equals + 1);
                if (kind != Setting.Irrelevant) rawValue = value.ToString();
                var quoted = false;
                var syntax = ReadValueSyntax(value, ref quoted);
                while (syntax == ValueSyntax.Continuation && index + 1 < lines.Length)
                {
                    continued = true;
                    syntax = ReadValueSyntax(TrimCarriageReturn(lines[++index]), ref quoted);
                }
                if (syntax != ValueSyntax.Complete)
                {
                    error = kind == Setting.Irrelevant
                        ? "unsupported config syntax"
                        : $"unparsable value for {section}.{key}";
                    return false;
                }
            }

            assignments.Add(new(section, key, kind, rawValue, continued));
        }
        return true;
    }

    private enum ValueSyntax { Complete, Continuation, Invalid }

    // Validate lexical structure without decoding or retaining irrelevant values.
    private static ValueSyntax ReadValueSyntax(ReadOnlySpan<char> value, ref bool quoted)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var c = value[index];
            if (!quoted && c is '#' or ';') break;
            if (c == '"') quoted = !quoted;
            else if (c == '\\')
            {
                if (++index == value.Length) return ValueSyntax.Continuation;
                if (value[index] is not ('\\' or '"' or 'n' or 't' or 'b')) return ValueSyntax.Invalid;
            }
            else if (c != '\t' && char.IsControl(c)) return ValueSyntax.Invalid;
        }
        return quoted ? ValueSyntax.Invalid : ValueSyntax.Complete;
    }

    private static string TrimCarriageReturn(string line) => line.EndsWith('\r') ? line[..^1] : line;

    private static bool HasControlCharacter(string line) => line.Any(c => c != '\t' && char.IsControl(c));
}

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Mcg.AgentOrchestrator.Core;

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
    // (https://git-scm.com/docs/git-config). Sections and keys are case-insensitive.
    internal static Setting Classify(string section, string? subsection, string key) =>
        (section.ToLowerInvariant(), subsection, key.ToLowerInvariant()) switch
        {
            // git-config, "Includes".
            ("include", null, _) or ("includeif", not null, _) => Setting.Include,

            // index.adoc and status.adoc. Include future keys in these sections.
            ("index" or "status", _, _) => Setting.Unmodeled,

            // extensions.adoc and setup.c (check_repo_format). Git treats subsection keys as unknown extensions.
            ("extensions", null, "objectformat") => Setting.ObjectFormat,
            ("extensions", null, "worktreeconfig") => Setting.WorktreeConfig,
            ("extensions", _, _) => Setting.UnknownExtension,

            // core.adoc.
            ("core", null, "filemode") => Setting.FileMode,
            ("core", null, "ignorecase") => Setting.IgnoreCase,
            ("core", null, "bare") => Setting.Bare,
            ("core", null, "autocrlf") => Setting.AutoCrlf,
            ("core", null, "symlinks") => Setting.Boolean,
            ("core", null, "logallrefupdates") => Setting.LogAllRefUpdates,
            ("core", null, "repositoryformatversion") => Setting.RepositoryFormatVersion,
            ("core", null, "editor" or "pager" or "sshcommand") => Setting.Command,
            ("core", null, "excludesfile" or "attributesfile") => Setting.LegacyCorePath,
            ("core", null, "precomposeunicode" or "protectntfs" or "protecthfs" or "checkstat" or
                "trustctime" or "untrackedcache" or "fsmonitor" or "fsmonitorhookversion" or "splitindex" or
                "worktree" or "ignorestat" or "quotepath" or "eol" or "safecrlf" or "sparsecheckout" or
                "sparsecheckoutcone" or "checkroundtripencoding" or "usereplacerefs" or "abbrev" or
                "compression" or "loosecompression" or "hookspath" or "askpass" or "commentchar" or
                "commentstring" or "whitespace" or "fsync" or "fsyncmethod" or "fsyncobjectfiles" or
                "createobject" or "hidedotfiles" or "unsetenvvars") => Setting.Unmodeled,
            // core.adoc and environment.c (git_default_core_config), including newer Git versions.
            ("core", null, "warnambiguousrefs" or "disambiguate" or "lockfilepid" or "usenanosec")
                => Setting.Unmodeled,
            // Git 2.45 Documentation/config/core.txt and compat/mingw.c (mingw_core_config).
            ("core", null, "restrictinheritedhandles") => Setting.Unmodeled,

            // Git for Windows FAQ, "Long paths", and compat/mingw.c::mingw_core_config (fscache).
            ("core", null, "longpaths" or "fscache") => Setting.Boolean,

            // feature.adoc, sparse.adoc, attr.adoc, diff.adoc and submodule.adoc.
            ("feature", null, "manyfiles") or ("sparse", null, "expectfilesoutsideofpatterns") or
            ("attr", null, "tree") or
            ("diff", null, "renames" or "renamelimit" or "ignoresubmodules" or "submodule" or "algorithm") or
            ("submodule", not null, "ignore") => Setting.Unmodeled,

            // gitattributes, "filter". The attribute guard proves no active conversion driver.
            ("filter", not null, "clean" or "process") => Setting.Text,

            // advice.adoc, color.adoc and pager.adoc. See advice.c and builtin/commit.c for the color slots.
            ("advice", null, _) or ("color", null, "ui" or "pager" or "advice" or "status") or
            ("color", "advice", "hint" or "reset") or
            ("color", "status", "header" or "added" or "updated" or "changed" or "untracked" or
                "branch" or "nobranch" or "localbranch" or "remotebranch" or "unmerged") or
            ("pager", null, "color") => Setting.Unmodeled,

            // pack.adoc, push.adoc and git-commit, "Discussion" (encoding).
            // environment.c (git_default_config) validates these during startup.
            ("pack", null, "packsizelimit" or "compression") or ("push", null, "default") => Setting.Unmodeled,
            ("i18n", null, "commitencoding" or "logoutputencoding") => Setting.Text,
            // mailmap.adoc and Git 2.53's environment.c (git_default_mailmap_config).
            ("mailmap", null, "file") => Setting.Unmodeled,
            ("mailmap", null, "blob") => Setting.Text,

            // Git's repo-settings.c (prepare_repo_settings) validates these even for rev-parse.
            // core.adoc.
            ("core", null, "commitgraph" or "multipackindex" or "maxtreedepth" or
                "deltabasecachelimit" or "packedgitwindowsize" or "packedgitlimit") => Setting.Unmodeled,
            // feature.adoc, fetch.adoc and gc.adoc.
            ("feature", null, "experimental") or ("fetch", null, "negotiationalgorithm" or "writecommitgraph") or
            ("gc", null, "writecommitgraph") => Setting.Unmodeled,
            // commitgraph.adoc and pack.adoc.
            ("commitgraph", null, "generationversion" or "readchangedpaths" or "changedpathsversion") or
            ("pack", null, "usesparse" or "readreverseindex" or "usebitmapboundarytraversal" or "usepathwalk")
                => Setting.Unmodeled,

            // remote.adoc, user.adoc and branch.adoc. Ref lookup can depend on these,
            // or Git can reject them during configuration load.
            ("remote", not null, "promisor" or "partialclonefilter") or
            ("user", null, "useconfigonly") or ("branch", null, "autosetupmerge" or "autosetuprebase")
                => Setting.Unmodeled,
            ("user" or "author" or "committer", null, "name" or "email") or
            ("branch", null, "sort") => Setting.Text,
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
        string? subsection = null;
        var lines = (text.StartsWith('\uFEFF') ? text[1..] : text).Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = TrimCarriageReturn(lines[index]).TrimStart(' ', '\t');
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[')
            {
                if (HasControlCharacter(line) ||
                    !GitRefStoreReader.TryParseConfigSection(line, out section, out var hasSubsection))
                {
                    error = "unsupported config section";
                    return false;
                }
                subsection = hasSubsection ? ReadValidatedSubsection(line) : null;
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
            var kind = Classify(section, subsection, key);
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

    private static string ReadValidatedSubsection(string line)
    {
        // TryParseConfigSection already checked the quotes and escapes. Git takes each escaped character literally.
        var subsection = new StringBuilder();
        for (var index = line.IndexOf('"') + 1; line[index] != '"'; index++)
        {
            if (line[index] == '\\') index++;
            subsection.Append(line[index]);
        }
        return subsection.ToString();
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

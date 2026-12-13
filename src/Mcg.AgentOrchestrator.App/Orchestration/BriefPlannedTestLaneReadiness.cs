using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Derived planning facts only: these findings never grant configuration approval or completion evidence.
internal static class BriefPlannedTestLaneReadiness
{
    internal const string PendingKind = "test-lane-placement-pending";
    internal const string ConfigurationKind = "test-lane-configuration";
    internal const string ManifestConflictDeferredKind = "planned-test-lane-manifest-conflict-deferred";
    private const string PlacementManifestPath = "config/acceptance-manifest.json";
    private const string PlacementCoveragePinPath = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AcceptanceExecutedLaneCoverageTests.cs";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Identifier = @"[A-Za-z_]\w*(?:[.+][A-Za-z_]\w*)*";
    private const string NewClass = @"\bnew\s+(?:test\s+class|class)\s+[`'""]?(?<name>" + Identifier + @")\b";
    private const string TestSourcePath = @"(?<![\w./\\])tests[/\\][\w./\\-]+\.cs\b";
    internal sealed record Declaration(string Name, string? Collection, IReadOnlyList<string> Siblings);

    internal static IReadOnlyList<GoalReadinessFinding> Evaluate(
        Goal goal, string repositoryRoot, string? projectHomeDirectory)
    {
        if (!goal.Tasks.Any(task => task.RequiredRole == AgentRole.Developer)) return [];
        var lines = PlanningLines(goal.Objective)
            .Concat(goal.Tasks.Where(task => task.RequiredRole == AgentRole.Developer)
                .SelectMany(task => PlanningLines(task.Description))).Distinct(StringComparer.Ordinal).ToArray();
        var manifestPath = AcceptanceManifestLocator.Resolve(repositoryRoot, projectHomeDirectory);
        try
        {
            var declarations = Declare(lines, repositoryRoot);
            // Project ownership selects the manifest location; it does not make a docs-only goal require one.
            // Existing manifests are still validated, and explicit test proposals require real lane inputs.
            if (declarations.Count == 0 && !File.Exists(manifestPath)) return [];
            if (!File.Exists(manifestPath))
                throw new MissingAcceptanceManifestException(
                    AcceptanceManifestLocator.SearchedLocations(repositoryRoot, projectHomeDirectory));
            if (AcceptanceManifestUnmergedProbe.IsUnmerged(repositoryRoot, manifestPath))
                return [new GoalReadinessFinding(GoalReadinessSeverity.Info, ManifestConflictDeferredKind,
                    "Planned-lane evaluation is deferred until the acceptance manifest conflict is resolved.", CanOverride: false)];

            var settings = AcceptanceGateEngineSettings.Load(repositoryRoot, projectHomeDirectory);
            declarations = ResolveSiblingCollections(declarations, repositoryRoot, settings.LaneTestSourceRoots);
            var lanes = settings.InfrastructureTestLanes;
            var descriptors = declarations.Select(item => new AcceptanceTestClassDescriptor(item.Name, item.Collection)).ToArray();
            lanes = AcceptanceLaneMembership.ResolveOwnedCollections(lanes, descriptors);
            // Validate filters even with no declarations; an empty extraction is not configuration evidence.
            _ = AcceptanceLaneMembership.LanesIncluding(lanes, "ReadinessConfigurationProbe");
            var findings = new List<GoalReadinessFinding>();
            foreach (var declaration in declarations)
            foreach (var (lane, patterns) in LaneSubstringCollisionCheck.SubstringSelections(lanes,
                         new AcceptanceTestClassDescriptor(declaration.Name, declaration.Collection)))
            {
                if (patterns.Count == 0) continue; // No selecting substring to report.
                var pending = lines.Any(line => HasPlacementPlan(line, declaration.Name, lane));
                var selectors = string.Join(", ", patterns.Select(pattern => $"FullyQualifiedName~{pattern.Trim('*')}"));
                findings.Add(new GoalReadinessFinding(
                    pending ? GoalReadinessSeverity.Info : GoalReadinessSeverity.Blocker,
                    pending ? PendingKind : LaneSubstringCollisionCheck.Rule,
                    $"New test class '{declaration.Name}' is selected by lane '{lane.Name}' through {selectors}. " +
                    (pending
                        ? "Pending planned placement: manifest/filter and pinned membership test work must still be implemented, owner-approved where required, and validated by completion and acceptance gates."
                        : "For owned placement, use a class name containing a FullyQualifiedName~ substring this lane already selects, " +
                          "and on the declaration line state its owned collection or place it beside a named existing sibling in that collection. " +
                          "Rename the class to avoid accidental selection, or explicitly plan consistent owned placement naming this lane and its manifest/filter and pinned membership test work.") +
                    $" Planned placement requires the manifest filter edit in {PlacementManifestPath} and the coverage pin edit in {PlacementCoveragePinPath} together.",
                    CanOverride: false));
            }
            return findings;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                          JsonException or InvalidOperationException or ArgumentException)
        {
            return [new GoalReadinessFinding(GoalReadinessSeverity.Blocker, ConfigurationKind,
                $"Cannot evaluate planned test lanes using '{manifestPath}': {exception.Message}", CanOverride: false)];
        }
    }

    internal static IReadOnlyList<Declaration> Declare(IReadOnlyList<string> lines, string root)
    {
        var result = new Dictionary<string, Declaration>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var declarations = Regex.Matches(line, NewClass, Options).Cast<Match>()
                .Concat(Regex.Matches(line, TestSourcePath, RegexOptions.CultureInvariant).Cast<Match>())
                .OrderBy(match => match.Index).ToArray();
            foreach (Match match in Regex.Matches(line, TestSourcePath, RegexOptions.CultureInvariant))
            {
                if (!IsDeclarationContext(line, match.Index) ||
                    BriefScopeSectionSelector.IsEvidenceOnly(line, match.Index, match.Length) ||
                    !IsNew(line, match.Index, match.Length)) continue;
                var path = match.Value.Replace('\\', '/');
                if (path.Split('/').Any(part => part is "." or ".." or "bin" or "obj") ||
                    File.Exists(Path.Combine(root, path))) continue;
                var name = TestIdentityFilenameAssumption.GetClassNameCandidate(path);
                if (name is not null && Regex.IsMatch(name, @"^[A-Za-z_]\w*$", RegexOptions.CultureInvariant))
                    result.TryAdd(name, PlacementFor(match, name));
            }
            foreach (Match match in Regex.Matches(line, NewClass, Options))
            {
                var name = match.Groups["name"].Value;
                if (IsDeclarationContext(line, match.Index) &&
                    (match.Value.Contains("test class", StringComparison.OrdinalIgnoreCase) || name.Contains("Tests", StringComparison.Ordinal)) &&
                    !ExistingClass(root, name)) result.TryAdd(name, PlacementFor(match, name));
            }

            Declaration PlacementFor(Match declaration, string name)
            {
                var end = declarations.FirstOrDefault(next => next.Index > declaration.Index)?.Index ?? line.Length;
                // Ownership belongs to this declaration, not to another class or sentence on the same line.
                var tail = Regex.Split(line[(declaration.Index + declaration.Length)..end], @"[.!?;]\s+", Options)[0];
                var collection = Regex.Match(tail,
                    "\\bcollection\\s*(?:\\(\\s*|[:=]\\s*)?[`'\"](?<name>[^`'\"]+)[`'\"]", Options);
                const string filler = @"(?:(?:the|an?|existing|sibling|test|class)\s+)*";
                var sibling = "(?:`(?<sibling>" + Identifier + ")`|(?<sibling>" + Identifier + @")(?![\w+/\\]|\.[A-Za-z_]))";
                // Lowercase prose after a conjunction or comma ends the sibling list.
                var continuationSibling = @"(?-i:(?=[`A-Z]))" + sibling;
                var placements = Regex.Matches(tail, @"\b(?:beside|alongside|next\s+to)\s+" + filler + sibling +
                    @"(?:(?:\s*,\s*(?:and\s+)?|\s+(?:and|or)\s+)" + filler + continuationSibling + ")*", Options);
                var siblings = placements.Cast<Match>().Where(placement => !Regex.IsMatch(tail[..placement.Index],
                        @"\b(?:not|never|without|avoid|instead\s+of)\b[^,;.!?]*$", Options))
                    .SelectMany(placement => placement.Groups["sibling"].Captures.Cast<Capture>())
                    .Select(capture => capture.Value).Where(value => value != name).Distinct(StringComparer.Ordinal).ToArray();
                return new Declaration(name, collection.Success ? collection.Groups["name"].Value : null, siblings);
            }
        }
        return result.Values.ToArray();
    }

    internal static IReadOnlyList<Declaration> ResolveSiblingCollections(
        IReadOnlyList<Declaration> declarations, string root, IReadOnlyList<string> sourceRoots)
    {
        if (!declarations.Any(item => item.Collection is null && item.Siblings.Count > 0)) return declarations;
        IReadOnlyList<AcceptanceTestClassDescriptor> sources;
        try
        {
            sources = AcceptanceTestClassSourceScanner.Scan(root,
                LaneTestSourceRootResolver.SourceFiles(root, sourceRoots.Select(LaneTestSourceRootResolver.Normalize).ToArray()));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                          InvalidOperationException or ArgumentException)
        {
            // Unreadable or unresolved source cannot establish ownership; retain the ordinary collision check.
            return declarations;
        }
        return declarations.Select(item =>
        {
            if (item.Collection is not null || item.Siblings.Count == 0) return item;
            string? collection = null;
            foreach (var sibling in item.Siblings)
            {
                var matches = sources.Where(source => source.FullName == sibling ||
                    (!sibling.Contains('.') && !sibling.Contains('+') && source.FullName.Split('.', '+').Last() == sibling)).ToArray();
                if (matches.Length != 1 || matches[0].Collection is not { } resolved ||
                    (collection is not null && collection != resolved)) return item;
                collection = resolved;
            }
            return item with { Collection = collection };
        }).ToArray();
    }

    private static bool IsDeclarationContext(string line, int index)
    {
        // A quoted command argument is not an instruction to introduce the named class.
        if (Regex.Matches(line, @"(?<!\w)(?:""[^""]*""|'[^']*')", Options).Cast<Match>()
            .Any(quote => quote.Index < index && index < quote.Index + quote.Length &&
                !Regex.IsMatch(quote.Value[1..^1], "^" + TestSourcePath + "$", RegexOptions.CultureInvariant))) return false;
        var prefix = line[..index];
        // Evidence/example labels and command instructions retain their meaning across clauses.
        if (Regex.IsMatch(prefix,
                @"^\s*(?:for\s+)?(?:example|illustrative|historical|history|previous|regex|command|evidence|run|execute|invoke)\b", Options))
            return false;
        // Only the introducing clause declares new work. A preceding purpose clause may describe
        // existing behavior, while arbitrary prose or executable arguments do not declare anything.
        var clauses = Regex.Split(prefix, @"[,;.!?]\s+", Options);
        // Command syntax retains its argument context across punctuation, including shell wrappers.
        // Bare arguments do not distinguish hyphenated prose from commands. Require an explicit
        // command name, PowerShell Verb-Noun casing, or switches/quoting for an unknown command.
        if (Regex.IsMatch(clauses[0],
                @"^\s*(?:echo\b|cmd(?:\.exe)?\s+(?:/[^\s]+\s+)*?/(?:c|k)(?=\s|$)|[\w./\\-]*[./\\][\w./\\-]*(?=\s|$)|[\w-]+-command\s+)", Options) ||
            Regex.IsMatch(clauses[0], @"^\s*[A-Z][a-z]+-[A-Z][A-Za-z]+\s+", RegexOptions.CultureInvariant) ||
            Regex.IsMatch(clauses[0],
                @"^\s*[\w-]+-[\w-]+\s+(?:.*\s)?(?:--?\w|/[A-Za-z]|[""'])", Options))
            return false;
        var context = clauses[^1];
        context = Regex.Replace(context, @"\bnew\s+(?:(?:test|source|class|file)\s+)*[`'""]?$", "", Options).Trim();
        return Regex.IsMatch(context, @"^(?:(?:add|create|introduce|implement)(?:\s+a)?\s*)?[`'""]?$", Options);
    }

    private static bool IsNew(string line, int index, int length) =>
        Regex.IsMatch(line[..index], @"\bnew\s+(?:(?:test|source|class|file)\s+)*[`'""]?$", Options) ||
        Regex.IsMatch(line[(index + length)..], @"^[`'""]?\s*\(new(?:\s+(?:test|source|class|file))*\)", Options);

    private static bool ExistingClass(string root, string name)
    {
        var tests = Path.Combine(root, "tests");
        return Directory.Exists(tests) && Directory.EnumerateFiles(tests, name.Split('.', '+').Last() + ".cs",
            SearchOption.AllDirectories).Any(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is "bin" or "obj"));
    }

    private static bool HasPlacementPlan(string line, string name, AcceptanceTestLane lane)
    {
        var filterChange = Regex.Match(line, @"\b(?:change|update|add|extend|exclude|include)\b[^;.!?]*\bfilter\b", Options);
        // A negated filter action is not planned placement; unrelated declaration clauses stay intact.
        if (!filterChange.Success || Regex.IsMatch(
                Regex.Split(line[..filterChange.Index], @"[;.!?]\s+", Options).Last(),
                @"\b(?:do not|don't|must not|will not|never|not adding|no new)\b", Options)) return false;
        var normalizedPaths = line.Replace('\\', '/');
        if (!Regex.IsMatch(line, @"\b(?:plan|planned|will|change|update|add)\b", Options) ||
            !Regex.IsMatch(line, "\\blane\\s+[`'\"]?" + Regex.Escape(lane.Name) + "[`'\"]?(?=[\\s,;:.]|$)", Options) ||
            !normalizedPaths.Contains(PlacementManifestPath, StringComparison.OrdinalIgnoreCase) ||
            !normalizedPaths.Contains(PlacementCoveragePinPath, StringComparison.OrdinalIgnoreCase)) return false;
        // Required test work needs its own affirmative action, independently of the filter change.
        var membershipWork = Regex.Match(line,
            @"\b(?:update|add|extend|create|implement|change)\s+(?:(?:the|a)\s+)?pinned\s+(?:lane\s+)?membership\s+test\b", Options);
        if (!membershipWork.Success || !Regex.IsMatch(
                Regex.Split(line[..membershipWork.Index], @"[;.!?]\s+|\b(?:and|but)\s+", Options).Last(),
                @"^\s*(?:(?:(?:we|this\s+change)\s+)?will\s+|(?:plan\s+to|must)\s+)?$", Options)) return false;
        // A class-specific selector is concrete planned work. Evaluate it with the canonical filter semantics.
        foreach (Match match in Regex.Matches(line, @"FullyQualifiedName(?:!~|!=|~|=)[^\s`'"",;]+",
                     RegexOptions.CultureInvariant))
        {
            var filter = match.Value;
            // Source manifests reject exact selectors, even though resolved owned-collection filters allow them.
            // Validate the complete token, including any unsupported suffix, rather than an identifier prefix.
            try { _ = AcceptanceCheckCommandBuilder.TranslateMtpFilter(filter).ToArray(); }
            catch (InvalidOperationException) { continue; }
            if (!filter.EndsWith(name, StringComparison.Ordinal) &&
                !filter.EndsWith(name.Split('.', '+').Last(), StringComparison.Ordinal)) continue;
            var planned = lane with { Filter = filter };
            var selected = AcceptanceLaneMembership.LanesIncluding([planned], name).Count > 0;
            if (filter.Contains('!') ? !selected : selected) return true;
        }
        return false;
    }

    private static IEnumerable<string> PlanningLines(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var scope = BriefScopeSectionSelector.FindScopeRegion(lines);
        var inNewTests = false;
        var fenced = false;
        var hasHeading = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = Regex.Replace(lines[index].Trim(), @"^(?:[-*+]\s+|\d+\.\s+)", "");
            if (line.StartsWith("```") || line.StartsWith("~~~")) { fenced = !fenced; continue; }
            if (fenced) continue;
            // Keep inline identifiers, paths and selectors; arbitrary command contents cannot declare a class.
            line = Regex.Replace(line, @"`([^`]*)`", match =>
                Regex.IsMatch(line[..match.Index], @"\b(?:lane|collection)\s*(?:\(\s*|[:=]\s*)?$", Options) ||
                match.Groups[1].Value.Replace('\\', '/').Equals(PlacementManifestPath, StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(match.Groups[1].Value, "^(?:" + Identifier + "|" + TestSourcePath +
                    @"|FullyQualifiedName(?:!~|~|!=|=)" + Identifier + ")$", RegexOptions.CultureInvariant)
                    ? match.Value : "");
            if (line.StartsWith('#'))
            {
                hasHeading = true;
                inNewTests = Regex.IsMatch(line.TrimStart('#').Trim(), @"^(?:new tests?|new test classes|test plan|test planning)$", Options);
                continue;
            }
            if (scope is { } range ? !(index >= range.Start && index < range.End) && !inNewTests
                : hasHeading && !inNewTests) continue;
            if (line.StartsWith('>') || line.StartsWith('"') || line.StartsWith('\'') ||
                Regex.IsMatch(line, @"^(?:[-*]\s+)?(?:dotnet|rg|git|pwsh|powershell)\b", Options)) continue;
            yield return line;
        }
    }
}

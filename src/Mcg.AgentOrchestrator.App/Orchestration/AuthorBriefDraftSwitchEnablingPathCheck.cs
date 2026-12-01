using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorBriefDraftSwitchEnablingPathCheck
{
    internal const string Name = "switch-enabling-path";

    private const RegexOptions Prose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Policy = @"\b(?:typed[ \t]+)?conductor[- \t]+policy\b(?:\.json\x60?)?";
    private const string SettingIdentifier = @"[A-Za-z_]\w*";
    private const string SettingQualifier = $@"(?:[.:]{SettingIdentifier})";
    private const string Setting =
        $@"(?:\x60{SettingIdentifier}{SettingQualifier}*\x60|" +
        $@"(?-i:(?<![\w./\\:\x60])(?:{SettingIdentifier}{SettingQualifier}+|" +
        @"(?=[A-Za-z_])[A-Z0-9_]*[a-z][a-z0-9_]*[A-Z]\w*)\b))";
    private static readonly Regex Heading = new(@"^(#{1,6})[ \t]+(.*?)(?:[ \t]+#+)?[ \t]*$", Prose);
    private static readonly Regex Trigger = new(@"\b(?:opt\s*[-\u2010-\u2014\u2212]\s*in|behind\s+a\s+flag|switch)\b", Prose);
    private static readonly Regex PolicySetting = new(
        $@"{Policy}(?:[ \t]+(?:setting|key|property)[ \t]+(?:is[ \t]+)?{Setting}|[ \t]+(?=\x60){Setting})" +
        $@"|{Setting}[ \t]+(?:setting[ \t]+)?(?:in|from|under|on)[ \t]+(?:the[ \t]+)?(?:\x60?\.orchestrator[/\\])?{Policy}", Prose);
    private static readonly Regex Citation = new(
        @"(?<![\w./\\:\-])(?<path>(?:[\w.-]+[/\\])*[\w.-]+\.cs):[1-9][0-9]*(?![\w:/\\])", Prose);
    private static readonly Regex CallerBefore = new(
        @"\b(?:(?:caller|call\s+site)(?:\s+(?:at|in|is))?|(?:is\s+)?enabled\s+by|" +
        @"enables?\s+(?:[\w\x60-]+\s+){0,4}(?:at|in|from))\s*[:=]?\s*\x60?$", Prose);
    private const string ExplicitArgument = @"(?:\x60[^\x60]+\x60|[A-Za-z_]\w*\s*:\s*\w+(?:\.\w+)*|true|false)";
    private static readonly Regex CallerAfter = new(
        @"^\x60?\s*(?:[:,\-\u2013\u2014]\s*)?(?:(?:is\s+(?:the\s+)?)?" +
        @"(?:non-test\s+|live\s+|enabling\s+)*(?:caller|call\s+site)|enables|" +
        $@"passes\s+{ExplicitArgument}\s+to\s+(?:\x60\w+(?:\.\w+)*\x60|\w+(?:\.\w+)*)" +
        @"\s+to\s+(?:enable|turn\s+on))\b", Prose);
    private static readonly Regex ClauseBoundary = new(@"[.!?;](?=\s|$)", Prose);

    internal static AuthorBriefDraftCheck Run(string markdown)
    {
        var sections = RelevantSections(markdown.ReplaceLineEndings("\n")).ToArray();
        if (!sections.Any(Trigger.IsMatch))
            return new(Name, true, "No opt-in, behind a flag or switch wording in What to build or Acceptance criteria.");

        return sections.Any(section => section.Split('\n').SelectMany(line => ClauseBoundary.Split(line)).Any(HasEnablingPath))
            ? new(Name, true, "The draft names an enabling path for the non-default behavior.")
            : new(Name, false, "Name a typed conductor policy setting or a non-test enabling caller cited as path:line in What to build or Acceptance criteria.");
    }

    private static IEnumerable<string> RelevantSections(string markdown)
    {
        var level = 0;
        var start = 0;
        foreach (var (line, index) in AuthorBriefDraftChecks.UnfencedLines(markdown))
        {
            var heading = Heading.Match(line);
            if (!heading.Success) continue;
            var headingLevel = heading.Groups[1].Length;
            if (level != 0 && headingLevel <= level)
            {
                yield return markdown[start..index];
                level = 0;
            }

            var title = heading.Groups[2].Value.Trim().TrimEnd(':').TrimEnd();
            if (level == 0 && (title.Equals("What to build", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("Acceptance criteria", StringComparison.OrdinalIgnoreCase)))
            {
                level = headingLevel;
                start = index;
            }
        }

        if (level != 0) yield return markdown[start..];
    }

    private static bool HasEnablingPath(string line)
    {
        if (PolicySetting.IsMatch(line)) return true;
        return Citation.Matches(line).Any(citation =>
        {
            var segments = citation.Groups["path"].Value.Split('/', '\\');
            return !segments[0].Equals("tests", StringComparison.OrdinalIgnoreCase) &&
                !segments.Any(segment => segment is "." or ".." ||
                    segment.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)) &&
                (CallerBefore.IsMatch(line[..citation.Index]) ||
                    CallerAfter.IsMatch(line[(citation.Index + citation.Length)..]));
        });
    }
}

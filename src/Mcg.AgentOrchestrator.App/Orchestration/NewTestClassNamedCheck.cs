using System.Text;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class NewTestClassNamedCheck
{
    internal const string Name = "new-test-class-named";
    private const RegexOptions ProseOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Heading = new(
        @"^(?<level>#{1,6})(?:[ \t]+(?<title>.*?)(?:[ \t]+#+)?[ \t]*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex QuotedProse = new(@"""[^""]*""|“[^”]*”", RegexOptions.CultureInvariant);
    private static readonly Regex TestRequest = new(
        @"\b(?:(?<reference>the(?:\s+same)?|that|this|these|those)\s+)?" +
        @"(?:(?<quantity>[0-9]+|[a-z]+)\s+)?" +
        @"(?:new\s+test\s+file(?<plural>s)?\b|(?:new|committed)\s+test\s+class(?<plural>es)?\b" +
        // Count a class and the file that contains it as one request.
        @"(?:(?:\s+(?:named\s+)?`?[A-Za-z_]\w*`?)?\s+in\s+" +
        @"(?:(?:a|an|the|this|that|another|some|any|each|every|my|your|its|his|her|our|their|" +
        @"(?:the\s+)?`?[A-Za-z_]\w*`?['’]s?)\s+)?" +
        @"(?:own\s+)?new\s+test\s+file\b)?)",
        ProseOptions);
    private static readonly Regex TestSourcePath = new(
        @"(?<![\w./\\:])tests/(?:(?!\.{1,2}/)[\w.-]+/)*[\w.-]+\.cs(?![\w/\\-]|\.[\w.])",
        ProseOptions);
    // Skip calls with their type and value arguments, which may also look like class names.
    // A spaced parenthesis after a bare identifier can introduce its path.
    private static readonly Regex MethodInvocation = new(
        @"\b(?:[A-Za-z_]\w*\.)*[A-Za-z_]\w*`?" +
        @"(?:[ \t]*<(?:(?>[^<>\r\n]+)|<(?<angle>)|>(?<-angle>))*(?(angle)(?!))>`?[ \t]*)?" +
        @"\((?:(?>[^()\r\n]+)|\((?<paren>)|\)(?<-paren>))*(?(paren)(?!))\)",
        RegexOptions.CultureInvariant);
    private static readonly Regex ClassIdentifier = new(
        @"(?:`[A-Za-z_]\w*`|(?<![\w./\\-])(?=[A-Za-z0-9_]*[a-z0-9])(?=(?:[a-z0-9_]*[A-Z]){2})[A-Z]\w*(?![\w/\\-]|\.[\w.]))" +
        @"(?!`?\()",
        RegexOptions.CultureInvariant);

    private static int RequestedCount(Match request)
    {
        var quantity = request.Groups["quantity"].Value;
        var statedCount = int.TryParse(quantity, out var count) ? count : quantity.ToLowerInvariant() switch
        {
            "no" or "zero" or "each" or "every" or "any" => 0,
            "two" => 2,
            "three" => 3,
            "four" => 4,
            "five" => 5,
            "six" => 6,
            "seven" => 7,
            "eight" => 8,
            "nine" => 9,
            "ten" => 10,
            _ => 1
        };
        return statedCount == 0 ? 0 : Math.Max(statedCount, request.Groups["plural"].Success ? 2 : 1);
    }

    private static bool HasMissingDeclaration(string text)
    {
        var required = TestRequest.Matches(QuotedProse.Replace(text, " "))
            .Where(request => !request.Groups["reference"].Success)
            .Sum(request => (long)RequestedCount(request));
        if (required == 0) return false;

        var fileStems = TestSourcePath.Matches(text)
            .Select(path => Path.GetFileNameWithoutExtension(path.Value))
            .ToHashSet(StringComparer.Ordinal);
        if (fileStems.Count < required) return true;

        // New public test classes use filenames matching their class names. Require each name in prose too.
        var prose = MethodInvocation.Replace(TestSourcePath.Replace(text, " "), " ");
        var classes = ClassIdentifier.Matches(prose)
            .Select(identifier => identifier.Value.Trim('`'))
            .Distinct(StringComparer.Ordinal);
        return classes.Count(fileStems.Contains) < required;
    }

    internal static AuthorBriefDraftCheck Run(string markdown)
    {
        var unnamed = Unnamed(markdown);
        return unnamed.Count == 0
            ? new(Name, true, "No numbered build item or criterion asks for an unnamed new test class.")
            : new(Name, false, $"Missing class name or test file path in {string.Join(", ", unnamed)}. " +
                "Name each new test class as Class plus path in the same item, " +
                "for example `ExampleTests` in `tests/<Project>.Tests/ExampleTests.cs`.");
    }

    internal static IReadOnlyList<string> Unnamed(string markdown)
    {
        var unnamed = new List<string>();
        var item = new StringBuilder();
        string? sectionLabel = null;
        string? itemNumber = null;

        foreach (var (line, _) in AuthorBriefDraftChecks.UnfencedLines(markdown))
        {
            var heading = Heading.Match(line);
            if (heading.Success)
            {
                FinishItem();
                var level = heading.Groups["level"].Length;
                if (level <= 2)
                {
                    sectionLabel = (level, heading.Groups["title"].Value.ToUpperInvariant()) switch
                    {
                        (2, "WHAT TO BUILD") => "build item",
                        (2, "ACCEPTANCE CRITERIA") => "criterion",
                        _ => null
                    };
                }
                continue;
            }

            if (sectionLabel is null) continue;
            if (string.IsNullOrWhiteSpace(line))
            {
                FinishItem();
                continue;
            }

            var number = BriefLint.NumberedLine().Match(line);
            if (number.Success)
            {
                FinishItem();
                itemNumber = number.Groups["number"].Value;
            }

            if (itemNumber is not null) item.AppendLine(line);
        }

        FinishItem();
        return unnamed;

        void FinishItem()
        {
            if (itemNumber is null) return;

            if (HasMissingDeclaration(item.ToString()))
            {
                unnamed.Add($"{sectionLabel} {itemNumber}");
            }

            itemNumber = null;
            item.Clear();
        }
    }
}

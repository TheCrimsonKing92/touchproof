namespace Mcg.AgentOrchestrator.Core;

public static class NewFileCitationMarkerRule
{
    private const string NewWord = "new";
    private const string FileWord = "file";
    private const string Dash = "—";
    private const string NewFilePattern = NewWord + @"[ \t]+" + FileWord;

    internal const string CreateVerb = "create";
    internal const string AddVerb = "add";
    internal const string NewFileWords = NewWord + " " + FileWord;
    internal const string BareMarker = "(" + NewWord + ")";
    internal const string ParenthesizedMarker = "(" + NewFileWords + ")";
    internal const string DescriptiveMarkerStart = Dash + " " + NewWord;
    internal const string DashMarker = DescriptiveMarkerStart + " " + FileWord;

    public const string PrefixPattern = @"(?i)(?:\b" + NewFilePattern + @"\b|\b(?:" + CreateVerb + "|" + AddVerb +
        @")\b(?:[ \t]+(?:a|an|the|new))?|(?<!\w)[*_]{0,3}" + NewWord +
        @"(?:[ \t]+" + FileWord + @")?[*_]{0,3}:)[^`\r\n]{0,24}$";
    public const string SuffixPattern = @"(?i)^[ \t]*(?:[*_]{1,3}[ \t]*)?(?:" + Dash + @"[ \t]*" + NewWord + @"[ \t]+(?:" + FileWord +
        @"\b|(?:[A-Za-z][A-Za-z/-]*[ \t]+){0,3}(?:store|class|record|interface|enum|struct|test|fixture|script|document|receipt|file)\b(?=[ \t]*(?:[.,;:]|$)))|\([ \t]*" +
        NewWord + @"[ \t]*\)|\([ \t]*" + NewFilePattern + @"[ \t]*\)|\([ \t]*" +
        NewFilePattern + @"[ \t]*[,;:][ \t]*[^)\s][^)]*\))";

    public const string ExemplarLine = "- " + CreateVerb + " `src/PlannerMarkerExample.cs` " + ParenthesizedMarker;

    internal const string LabelGuidance = "A leading New: or New file: label (any case) or an emphasis-wrapped path followed by (new file) also counts.";

    public const string AcceptedMarkersSentence = "Mark a new file with " + BareMarker + ", " + ParenthesizedMarker +
        " (optionally with details inside the parentheses), " + DashMarker + ", or " + DescriptiveMarkerStart +
        " <words> <kind> after the path or with " + CreateVerb + ", " + AddVerb + ", or " + NewFileWords +
        " before it, as in \"" + ExemplarLine + "\". " + LabelGuidance;
}

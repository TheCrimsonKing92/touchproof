using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ExecutorSshdKeepAliveConfig
{
    internal const string Interval = "ClientAliveInterval";
    internal const string CountMax = "ClientAliveCountMax";
    internal const string IntervalValue = "30";
    internal const string CountMaxValue = "4";
    internal const string Newline = @"\r\n|\r|\n";
    internal const string FinalNewline = @"(?:\r\n|\r|(?<!\r)\n)\z";
    private const string Start = @"(?:\A|(?<=\n)|(?<=\r)(?!\n))[^\S\r\n]*";
    private const string Boundary = @"(?=[\s=]|\z)";
    internal const string MatchStart = Start + "Match" + Boundary;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static string DirectivePattern(string name, bool commented) =>
        Start + (commented ? @"#[^\S\r\n]*" : "") + name + Boundary + @"[^\r\n]*";

    internal static string Apply(string text)
    {
        var match = Regex.Match(text, MatchStart, Options);
        var firstNewline = Regex.Match(text, Newline);
        var newline = firstNewline.Success ? firstNewline.Value : "\r\n";
        var global = match.Success ? text[..match.Index] : text;
        global = SetDirective(global, Interval, IntervalValue, newline);
        global = SetDirective(global, CountMax, CountMaxValue, newline);
        if (match.Success) return global + text[match.Index..];
        return EndsWithNewline(text) ? global : Regex.Replace(global, FinalNewline, "");
    }

    private static string SetDirective(string global, string name, string value, string newline)
    {
        var line = name + " " + value;
        var activePattern = DirectivePattern(name, commented: false);
        var first = Regex.Match(global, activePattern, Options);
        if (first.Success)
        {
            var duplicates = new Regex(activePattern + "(?:" + Newline + @"|\z)", Options);
            global = duplicates.Replace(global, "", int.MaxValue, first.Index + first.Length);
        }
        else
        {
            first = Regex.Match(global, DirectivePattern(name, commented: true), Options);
        }
        if (first.Success) return global.Remove(first.Index, first.Length).Insert(first.Index, line);
        if (global.Length == 0 || EndsWithNewline(global)) return global + line + newline;
        return global + newline + line;
    }

    private static bool EndsWithNewline(string text) => text.EndsWith('\r') || text.EndsWith('\n');
}

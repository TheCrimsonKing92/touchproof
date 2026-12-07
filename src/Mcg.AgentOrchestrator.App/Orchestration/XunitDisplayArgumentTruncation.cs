using System.Text;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class XunitDisplayArgumentTruncation
{
    private const int MaxLength = 50;
    private const string Ellipsis = "\u00B7\u00B7\u00B7";

    internal static string Render(string selector)
    {
        StringBuilder? rendered = null;
        var openingQuote = -1;
        var copiedThrough = 0;
        for (var index = 0; index < selector.Length; index++)
        {
            if (selector[index] == '\\')
            {
                // Consume escape pairs so only unescaped quotes delimit a literal.
                index++;
                continue;
            }

            if (selector[index] != '"')
                continue;

            if (openingQuote < 0)
            {
                openingQuote = index;
                continue;
            }

            if (index - openingQuote - 1 > MaxLength)
            {
                rendered ??= new StringBuilder(selector.Length);
                var cut = openingQuote + 1 + MaxLength;
                rendered.Append(selector.AsSpan(copiedThrough, cut - copiedThrough))
                    .Append('"').Append(Ellipsis);
                copiedThrough = index + 1;
            }

            openingQuote = -1;
        }

        return rendered is null
            ? selector
            : rendered.Append(selector.AsSpan(copiedThrough)).ToString();
    }
}

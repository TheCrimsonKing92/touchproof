using System.Text;

namespace Mcg.AgentOrchestrator.Core;

internal readonly record struct OneLineTextOptions(
    bool CollapseCrLf = true,
    bool ReplaceTab = true,
    bool ReplaceNel = true,
    char? QuoteReplacement = null,
    int? MaxLength = null);

internal static class OneLineText
{
    internal static string Flatten(string value, OneLineTextOptions? options = null)
    {
        var settings = options ?? new OneLineTextOptions(CollapseCrLf: true);
        if (settings.MaxLength is < 0)
            throw new ArgumentOutOfRangeException(nameof(options));

        var limit = Math.Min(value.Length, settings.MaxLength ?? value.Length);
        var result = new StringBuilder(limit);
        for (var index = 0; index < value.Length && result.Length < limit; index++)
        {
            var character = value[index];
            result.Append(character switch
            {
                '\r' or '\n' => ' ',
                '\t' when settings.ReplaceTab => ' ',
                '\u0085' when settings.ReplaceNel => ' ',
                '"' when settings.QuoteReplacement is { } replacement => replacement,
                _ => character
            });

            if (character == '\r' && settings.CollapseCrLf &&
                index + 1 < value.Length && value[index + 1] == '\n')
                index++;
        }
        return result.ToString();
    }
}

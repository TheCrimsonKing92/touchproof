using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class GitConfigValueParser
{
    internal static bool TryParse(ReadOnlySpan<char> text, out string value)
    {
        value = "";
        var decoded = new StringBuilder();
        var quoted = false;
        var trailingWhitespaceStart = -1;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (!quoted && character is '#' or ';') break;
            if (!quoted && character is ' ' or '\t')
            {
                if (decoded.Length == 0) continue;
                if (trailingWhitespaceStart < 0) trailingWhitespaceStart = decoded.Length;
                decoded.Append(character);
                continue;
            }

            trailingWhitespaceStart = -1;
            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (character == '\\')
            {
                // The scanner reads physical lines, so a continuation needs the Git fallback.
                if (++index == text.Length) return false;
                character = text[index] switch
                {
                    '\\' or '"' => text[index],
                    'n' => '\n',
                    't' => '\t',
                    'b' => '\b',
                    _ => '\0',
                };
                if (character == '\0') return false;
            }
            else if (character != '\t' && char.IsControl(character))
                return false;
            decoded.Append(character);
        }

        if (quoted) return false;
        if (trailingWhitespaceStart >= 0) decoded.Length = trailingWhitespaceStart;
        value = decoded.ToString();
        return true;
    }

    internal static bool EndsWithContinuation(ReadOnlySpan<char> text)
    {
        var index = text.Length;
        while (index > 0 && text[index - 1] == '\\') index--;
        return (text.Length - index) % 2 != 0;
    }
}

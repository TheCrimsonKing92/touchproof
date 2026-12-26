using System.Text;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorBriefDraftDocumentSet
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static (string First, bool Differ)? Split(string output)
    {
        try
        {
            var bytes = StrictUtf8.GetBytes(output);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowMultipleValues = true });
            if (!reader.Read()) return null;
            var start = (int)reader.TokenStartIndex;
            reader.Skip();
            var end = (int)reader.BytesConsumed;
            var first = bytes.AsSpan(start, end - start);
            var multiple = false;
            var differ = false;
            while (reader.Read())
            {
                // The reader accepts adjacent values too. Require a JSON whitespace gap.
                start = (int)reader.TokenStartIndex;
                if (start == end) return null;
                reader.Skip();
                end = (int)reader.BytesConsumed;
                multiple = true;
                differ |= !first.SequenceEqual(bytes.AsSpan(start, end - start));
            }
            return multiple ? (StrictUtf8.GetString(first), differ) : null;
        }
        catch (JsonException) { return null; }
        catch (EncoderFallbackException) { return null; }
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed class CriterionObservationKindJsonConverter : JsonConverter<CriterionObservationKind>
{
    public override CriterionObservationKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
            return (CriterionObservationKind)value;

        if (reader.TokenType == JsonTokenType.String)
        {
            var name = reader.GetString();
            if (string.Equals(name, nameof(CriterionObservationKind.Runtime), StringComparison.OrdinalIgnoreCase))
                return CriterionObservationKind.Runtime;
            if (string.Equals(name, nameof(CriterionObservationKind.RepositoryState), StringComparison.OrdinalIgnoreCase))
                return CriterionObservationKind.RepositoryState;
        }

        throw new JsonException("Scope.Kind must be Runtime, RepositoryState, or an integer.");
    }

    public override void Write(Utf8JsonWriter writer, CriterionObservationKind value, JsonSerializerOptions options) =>
        writer.WriteNumberValue((int)value);
}

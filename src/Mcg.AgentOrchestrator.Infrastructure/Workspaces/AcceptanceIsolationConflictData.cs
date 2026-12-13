using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceIsolationConflictData
{
    internal const string CollectionKey = "Mcg.AcceptanceIsolationConflict.Collection";
    internal const string ClassNamesKey = "Mcg.AcceptanceIsolationConflict.ClassNames";

    internal static InvalidDataException Attach(
        InvalidDataException exception, string collection, IEnumerable<string> classNames)
    {
        exception.Data[CollectionKey] = collection;
        exception.Data[ClassNamesKey] = classNames.Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToImmutableArray();
        return exception;
    }

    internal static bool TryRead(
        Exception exception, out string collection, out IReadOnlyList<string> classNames)
    {
        if (exception is InvalidDataException &&
            exception.Data[CollectionKey] is string name &&
            exception.Data[ClassNamesKey] is ImmutableArray<string> classes && !classes.IsDefaultOrEmpty)
        {
            collection = name;
            classNames = classes;
            return true;
        }

        collection = "";
        classNames = [];
        return false;
    }
}

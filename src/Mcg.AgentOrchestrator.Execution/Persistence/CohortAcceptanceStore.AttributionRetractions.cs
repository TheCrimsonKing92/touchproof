using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class CohortAcceptanceStore
{
    private static void EnsureRetractionSchema(SqliteConnection connection)
    {
        // CohortAcceptanceStoreSetup creates this schema during construction.
    }
}

using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record PortfolioProject(
    string Id,
    string Title,
    string? ParentProjectId,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);

public sealed record PortfolioEpic(
    string Id,
    string Title,
    string? ProjectId,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    string? Description = null,
    bool Program = false);

public sealed record PortfolioMembership(
    string EpicId,
    string EpicTitle,
    string? ProjectId,
    string? ProjectTitle);

public enum PortfolioMemberKind { Goal, BacklogItem }

// A null kind is an unresolved request; portfolio.db does not own goal/backlog existence.
public sealed record PortfolioAssignmentRequest(string RequestedId, PortfolioMemberKind? Kind, string? MemberId);

public enum PortfolioAssignmentOutcome { Assigned, AlreadyMember, MovedFrom, Unknown }

public sealed record PortfolioAssignmentResult(
    PortfolioAssignmentRequest Request, PortfolioAssignmentOutcome Outcome, string? PreviousEpicId)
{
    public string Token => Outcome switch
    {
        PortfolioAssignmentOutcome.Assigned => "assigned",
        PortfolioAssignmentOutcome.AlreadyMember => "already-member",
        PortfolioAssignmentOutcome.MovedFrom => $"moved-from {PreviousEpicId}",
        PortfolioAssignmentOutcome.Unknown => "unknown",
        _ => throw new InvalidOperationException($"Unknown portfolio assignment outcome: {Outcome}.")
    };
}

public sealed record PortfolioEpicMember(
    string EpicId,
    PortfolioMemberKind Kind,
    string MemberId,
    DateTimeOffset CreatedAt,
    string CreatedBy);

public sealed record PortfolioClusterSuggestion(
    string Id,
    string Signal,
    string Title,
    string Evidence,
    IReadOnlyList<string> GoalIds,
    IReadOnlyList<string> BacklogItemIds,
    DateTimeOffset CreatedAt);

public sealed record PortfolioEpicRollup(
    PortfolioEpic Epic,
    PortfolioProject? Project,
    int GoalCount,
    int BacklogItemCount,
    int ActiveCount,
    int VerifiedCount,
    int ParkedCount,
    int LandedCount,
    DateTimeOffset? NewestTransitionAt);

public sealed record PortfolioGoalRow(
    Goal Goal,
    PortfolioEpic Epic,
    PortfolioProject? Project,
    DateTimeOffset? NewestTransitionAt);

public sealed class PortfolioStore
{
    private const int MaxBusyRetries = 6;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _dbPath;
    private readonly SqliteOpenMode _mode;

    public PortfolioStore(string dbPath) : this(dbPath, SqliteOpenMode.ReadWriteCreate)
    {
        Setup(dbPath);
    }

    private PortfolioStore(string dbPath, SqliteOpenMode mode)
    {
        _dbPath = dbPath;
        _mode = mode;
    }

    // Assignment can inspect older stores without running setup before validation.
    internal static PortfolioStore OpenForMembershipAssignment(string dbPath, bool readOnly) =>
        new(dbPath, readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite);

    public static PortfolioStore OpenReadOnly(string dbPath)
    {
        if (!File.Exists(dbPath))
            throw SchemaSetupRequired(dbPath, StoreSchemaState.Missing);

        var store = new PortfolioStore(dbPath, SqliteOpenMode.ReadOnly);
        using var conn = store.OpenConnection();
        var state = StoreSchemaVersions.Verify(conn, StoreSchemaRegistry.Portfolio);
        if (state != StoreSchemaState.Current)
            throw StoreSchemaDiagnostics.WithCompatibility(SchemaSetupRequired(dbPath, state), state,
                conn, StoreSchemaRegistry.Portfolio, dbPath);
        return store;
    }

    public static async Task<(PortfolioEpic Epic, PortfolioProject? Project,
        IReadOnlyList<PortfolioEpicMember> Members, EpicPlan Plan)> ReadEpicAsync(
        SqliteConnection connection, string path, string reference, CancellationToken cancellationToken = default)
    {
        var state = StoreSchemaVersions.Verify(connection, StoreSchemaRegistry.Portfolio);
        if (state != StoreSchemaState.Current) throw SchemaSetupRequired(path, state);
        var epic = await ResolveEpicAsync(connection, reference, cancellationToken)
            ?? throw new InvalidOperationException($"Epic '{reference}' was not found.");
        PortfolioProject? project = null;
        if (epic.ProjectId is not null)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, title, parent_project_id, created_at, created_by, updated_at, updated_by FROM projects WHERE id = $id";
            command.Parameters.AddWithValue("$id", epic.ProjectId);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) project = ReadProject(reader);
        }
        var members = new List<PortfolioEpicMember>();
        await LoadEpicMembersAsync(connection, members, epic.Id, PortfolioMemberKind.Goal, "goal_epic_memberships", "goal_id", cancellationToken);
        await LoadEpicMembersAsync(connection, members, epic.Id, PortfolioMemberKind.BacklogItem, "backlog_epic_memberships", "backlog_item_id", cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return (epic, project, members, EpicPlanStore.Read(connection, epic.Id));
    }

    private static InvalidOperationException SchemaSetupRequired(string dbPath, StoreSchemaState state) =>
        new($"Portfolio store '{dbPath}' schema is {state} (expected version {StoreSchemaRegistry.Portfolio.CurrentVersion}); run setup.");

    private static string CreateConnectionString(string dbPath, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = mode,
            Pooling = false
        }.ToString();

    public async Task<PortfolioProject> AddProjectAsync(
        string title,
        string? parentProjectId = null,
        string actor = "operator",
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var project = new PortfolioProject(
            Guid.NewGuid().ToString("n"),
            RequireText(title, nameof(title)),
            NormalizeId(parentProjectId),
            now,
            RequireText(actor, nameof(actor)),
            now,
            RequireText(actor, nameof(actor)));

        return await WithBusyRetryAsync(async () =>
        {
            await using var conn = OpenConnection();
            await BeginImmediateAsync(conn, cancellationToken);
            try
            {
                if (project.ParentProjectId is not null)
                    await RequireProjectAsync(conn, project.ParentProjectId, cancellationToken);
                await InsertProjectAsync(conn, project, cancellationToken);
                await CommitAsync(conn, cancellationToken);
                return project;
            }
            catch
            {
                await RollbackQuietlyAsync(conn, cancellationToken);
                throw;
            }
        }, cancellationToken);
    }

    public async Task<PortfolioEpic> AddEpicAsync(
        string title,
        string? projectId = null,
        string actor = "operator",
        CancellationToken cancellationToken = default,
        string? description = null)
    {
        var now = DateTimeOffset.UtcNow;
        var epic = new PortfolioEpic(
            Guid.NewGuid().ToString("n"),
            RequireText(title, nameof(title)),
            NormalizeId(projectId),
            now,
            RequireText(actor, nameof(actor)),
            now,
            RequireText(actor, nameof(actor)),
            NormalizeDescription(description));

        return await WithBusyRetryAsync(async () =>
        {
            await using var conn = OpenConnection();
            await BeginImmediateAsync(conn, cancellationToken);
            try
            {
                if (epic.ProjectId is not null)
                    await RequireProjectAsync(conn, epic.ProjectId, cancellationToken);
                await InsertEpicAsync(conn, epic, cancellationToken);
                await CommitAsync(conn, cancellationToken);
                return epic;
            }
            catch
            {
                await RollbackQuietlyAsync(conn, cancellationToken);
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>Null fields are unchanged; a blank description clears it.</summary>
    public async Task<PortfolioEpic> UpdateEpicAsync(
        string epicId,
        string? title = null,
        string? description = null,
        string actor = "operator",
        CancellationToken cancellationToken = default,
        bool? program = null)
    {
        var newTitle = title is null ? null : RequireText(title, nameof(title));
        var updatedBy = RequireText(actor, nameof(actor));
        return await WithBusyRetryAsync(async () =>
        {
            await using var conn = OpenConnection();
            await BeginImmediateAsync(conn, cancellationToken);
            try
            {
                var epic = await ResolveEpicAsync(conn, epicId, cancellationToken)
                    ?? throw new InvalidOperationException($"Epic '{epicId}' was not found.");
                if (newTitle is not null)
                {
                    await using var duplicate = conn.CreateCommand();
                    duplicate.CommandText = "SELECT id FROM epics WHERE title = $title COLLATE NOCASE AND id <> $id LIMIT 1";
                    duplicate.Parameters.AddWithValue("$title", newTitle);
                    duplicate.Parameters.AddWithValue("$id", epic.Id);
                    if (await duplicate.ExecuteScalarAsync(cancellationToken) is string otherId)
                        throw new InvalidOperationException($"Epic title '{newTitle}' is already used by epic {otherId}.");
                }

                var updated = epic with
                {
                    Title = newTitle ?? epic.Title,
                    Description = description is null ? epic.Description : NormalizeDescription(description),
                    Program = program ?? epic.Program,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedBy = updatedBy
                };
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE epics SET title = $title, description = $description, program = $program, updated_at = $updated_at, updated_by = $updated_by WHERE id = $id";
                cmd.Parameters.AddWithValue("$title", updated.Title);
                cmd.Parameters.AddWithValue("$program", updated.Program);
                cmd.Parameters.AddWithValue("$description", (object?)updated.Description ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$updated_at", updated.UpdatedAt.ToString("O"));
                cmd.Parameters.AddWithValue("$updated_by", updated.UpdatedBy);
                cmd.Parameters.AddWithValue("$id", epic.Id);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                await CommitAsync(conn, cancellationToken);
                return updated;
            }
            catch
            {
                await RollbackQuietlyAsync(conn, cancellationToken);
                throw;
            }
        }, cancellationToken);
    }

    public async Task AssignEpicToProjectAsync(
        string epicId,
        string projectId,
        string actor = "operator",
        CancellationToken cancellationToken = default)
    {
        await WithBusyRetryAsync(async () =>
        {
            await using var conn = OpenConnection();
            await BeginImmediateAsync(conn, cancellationToken);
            try
            {
                await RequireEpicAsync(conn, epicId, cancellationToken);
                await RequireProjectAsync(conn, projectId, cancellationToken);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE epics SET project_id = $project_id, updated_at = $updated_at, updated_by = $updated_by WHERE id = $id";
                cmd.Parameters.AddWithValue("$project_id", projectId);
                cmd.Parameters.AddWithValue("$updated_at", DateTimeOffset.UtcNow.ToString("O"));
                cmd.Parameters.AddWithValue("$updated_by", RequireText(actor, nameof(actor)));
                cmd.Parameters.AddWithValue("$id", epicId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                await CommitAsync(conn, cancellationToken);
                return true;
            }
            catch
            {
                await RollbackQuietlyAsync(conn, cancellationToken);
                throw;
            }
        }, cancellationToken);
    }

    public Task AssignGoalToEpicAsync(string goalId, string epicId, string actor = "operator", CancellationToken cancellationToken = default) =>
        AssignMemberAsync("goal_epic_memberships", "goal_id", goalId, epicId, actor, cancellationToken);

    public static bool TryAssignNewGoalInStateTransaction(string statePath, string portfolioPath, string goalId, string epicId) =>
        StateDbWriteSession.TryExecute(statePath, connection =>
        {
            using var attached = connection.CreateCommand();
            attached.CommandText = "SELECT 1 FROM pragma_database_list WHERE name = 'goal_creation_portfolio'";
            if (attached.ExecuteScalar() is null)
            {
                using var attach = connection.CreateCommand();
                attach.CommandText = "ATTACH DATABASE $path AS goal_creation_portfolio";
                attach.Parameters.AddWithValue("$path", new Uri(Path.GetFullPath(portfolioPath)).AbsoluteUri + "?mode=rw");
                attach.ExecuteNonQuery();
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO goal_creation_portfolio.goal_epic_memberships (goal_id, epic_id, created_at, created_by)
                SELECT $goal, id, $createdAt, 'operator' FROM goal_creation_portfolio.epics WHERE id = $epic
                """;
            insert.Parameters.AddWithValue("$goal", goalId);
            insert.Parameters.AddWithValue("$epic", epicId);
            insert.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
            if (insert.ExecuteNonQuery() != 1)
                throw new InvalidOperationException($"EPIC_ASSIGN_FAILED goal {goalId} epic={epicId} reason=membership-not-inserted");
        });

    public Task AssignBacklogItemToEpicAsync(string backlogItemId, string epicId, string actor = "operator",
        CancellationToken cancellationToken = default, int? planAt = null) =>
        AssignMemberAsync("backlog_epic_memberships", "backlog_item_id", backlogItemId, epicId, actor, cancellationToken, planAt);

    public async Task<IReadOnlyList<PortfolioProject>> ListProjectsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        var projects = new List<PortfolioProject>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, parent_project_id, created_at, created_by, updated_at, updated_by FROM projects ORDER BY title COLLATE NOCASE, id";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            projects.Add(ReadProject(reader));
        return projects;
    }

    public async Task<IReadOnlyList<PortfolioEpic>> ListEpicsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        var epics = new List<PortfolioEpic>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, project_id, created_at, created_by, updated_at, updated_by, description, program FROM epics ORDER BY title COLLATE NOCASE, id";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            epics.Add(ReadEpic(reader));
        return epics;
    }

    public async Task<PortfolioMembership?> GetGoalMembershipAsync(string goalId, CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        return await GetMembershipAsync(conn, "goal_epic_memberships", "goal_id", goalId, cancellationToken);
    }

    public async Task<PortfolioMembership?> GetBacklogMembershipAsync(string backlogItemId, CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        return await GetMembershipAsync(conn, "backlog_epic_memberships", "backlog_item_id", backlogItemId, cancellationToken);
    }

    public async Task<IReadOnlyList<PortfolioEpicMember>> ListEpicMembersAsync(
        string epicId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        await RequireEpicAsync(conn, epicId, cancellationToken);

        var members = new List<PortfolioEpicMember>();
        await LoadEpicMembersAsync(conn, members, epicId, PortfolioMemberKind.Goal, "goal_epic_memberships", "goal_id", cancellationToken);
        await LoadEpicMembersAsync(conn, members, epicId, PortfolioMemberKind.BacklogItem, "backlog_epic_memberships", "backlog_item_id", cancellationToken);
        return members;
    }

    public async Task<(IReadOnlySet<string> Programs, IReadOnlyDictionary<string, string> BacklogEpics,
        IReadOnlyDictionary<string, string> GoalEpics)> ReadProgramMembershipsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        using var transaction = conn.BeginTransaction(deferred: true);
        var programs = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = conn.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM epics WHERE program = 1";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                programs.Add(reader.GetString(0));
        }
        var backlog = await LoadMembershipsAsync(conn, "backlog_epic_memberships", "backlog_item_id", cancellationToken, transaction);
        var goals = await LoadMembershipsAsync(conn, "goal_epic_memberships", "goal_id", cancellationToken, transaction);
        transaction.Commit();
        return (programs, backlog, goals);
    }

    public async Task<PortfolioEpic?> ResolveEpicAsync(string idOrTitle, CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        return await ResolveEpicAsync(conn, idOrTitle, cancellationToken);
    }

    internal async Task<string?> ResolveMembershipEpicIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection(SqliteOpenMode.ReadOnly);
        var epic = await ResolveEpicAsync(conn, reference, cancellationToken, includeDescription: false);
        return epic?.Id;
    }

    public async Task<PortfolioProject?> ResolveProjectAsync(string idOrTitle, CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        return await ResolveProjectAsync(conn, idOrTitle, cancellationToken);
    }

    public async Task<IReadOnlyList<PortfolioEpicRollup>> BuildEpicRollupsAsync(
        IReadOnlyCollection<Goal> goals,
        CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        var epics = await LoadEpicsAsync(conn, cancellationToken);
        var projects = (await LoadProjectsAsync(conn, cancellationToken)).ToDictionary(project => project.Id, StringComparer.Ordinal);
        var goalMemberships = await LoadMembershipsAsync(conn, "goal_epic_memberships", "goal_id", cancellationToken);
        var backlogMemberships = await LoadMembershipsAsync(conn, "backlog_epic_memberships", "backlog_item_id", cancellationToken);
        var goalsById = goals.ToDictionary(goal => goal.Id.Value, StringComparer.Ordinal);

        return epics
            .Select(epic =>
            {
                var epicGoals = goalMemberships
                    .Where(pair => pair.Value.Equals(epic.Id, StringComparison.Ordinal))
                    .Select(pair => goalsById.TryGetValue(pair.Key, out var goal) ? goal : null)
                    .Where(goal => goal is not null)
                    .Cast<Goal>()
                    .ToArray();
                var newest = epicGoals
                    .Select(NewestTransitionAt)
                    .Where(value => value is not null)
                    .Cast<DateTimeOffset>()
                    .DefaultIfEmpty()
                    .Max();
                return new PortfolioEpicRollup(
                    epic,
                    epic.ProjectId is not null && projects.TryGetValue(epic.ProjectId, out var project) ? project : null,
                    goalMemberships.Count(pair => pair.Value.Equals(epic.Id, StringComparison.Ordinal)),
                    backlogMemberships.Count(pair => pair.Value.Equals(epic.Id, StringComparison.Ordinal)),
                    epicGoals.Count(goal => goal.Status is GoalStatus.Active or GoalStatus.WaitingForHuman or GoalStatus.Draft),
                    epicGoals.Count(goal => goal.Status == GoalStatus.Verified),
                    epicGoals.Count(goal => goal.Status == GoalStatus.Parked),
                    epicGoals.Count(goal => goal.Status == GoalStatus.Completed),
                    newest == default ? null : newest);
            })
            .OrderBy(row => row.Project?.Title ?? "~")
            .ThenBy(row => row.Epic.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<IReadOnlyList<PortfolioGoalRow>> BuildPortfolioGoalRowsAsync(
        IReadOnlyCollection<Goal> goals,
        CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        var epics = (await LoadEpicsAsync(conn, cancellationToken)).ToDictionary(epic => epic.Id, StringComparer.Ordinal);
        var projects = (await LoadProjectsAsync(conn, cancellationToken)).ToDictionary(project => project.Id, StringComparer.Ordinal);
        var goalMemberships = await LoadMembershipsAsync(conn, "goal_epic_memberships", "goal_id", cancellationToken);

        return goals
            .Where(goal => goalMemberships.ContainsKey(goal.Id.Value))
            .Select(goal =>
            {
                var epic = epics[goalMemberships[goal.Id.Value]];
                var project = epic.ProjectId is not null && projects.TryGetValue(epic.ProjectId, out var resolvedProject)
                    ? resolvedProject
                    : null;
                return new PortfolioGoalRow(goal, epic, project, NewestTransitionAt(goal));
            })
            .OrderBy(row => row.Project?.Title ?? "~", StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Epic.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Goal.Id.Value, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<IReadOnlyList<PortfolioClusterSuggestion>> ReplaceSuggestionsAsync(
        IReadOnlyList<PortfolioClusterSuggestion> suggestions,
        CancellationToken cancellationToken = default)
    {
        return await WithBusyRetryAsync(async () =>
        {
            await using var conn = OpenConnection();
            await BeginImmediateAsync(conn, cancellationToken);
            try
            {
                await RunNonQueryAsync(conn, "DELETE FROM cluster_suggestions", cancellationToken);
                foreach (var suggestion in suggestions)
                    await InsertSuggestionAsync(conn, suggestion, cancellationToken);
                await CommitAsync(conn, cancellationToken);
                return suggestions;
            }
            catch
            {
                await RollbackQuietlyAsync(conn, cancellationToken);
                throw;
            }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<PortfolioClusterSuggestion>> ListSuggestionsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = OpenConnection();
        var suggestions = new List<PortfolioClusterSuggestion>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, signal, title, evidence, goal_ids_json, backlog_item_ids_json, created_at
            FROM cluster_suggestions
            ORDER BY created_at DESC, signal, title COLLATE NOCASE
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            suggestions.Add(ReadSuggestion(reader));
        return suggestions;
    }

    public async Task<IReadOnlyList<PortfolioAssignmentResult>> AssignManyAsync(
        string epicId,
        IReadOnlyList<PortfolioAssignmentRequest> members,
        bool dryRun,
        string actor = "operator",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(members);
        return await WithBusyRetryAsync(async () =>
        {
            await using var conn = OpenConnection(dryRun ? SqliteOpenMode.ReadOnly : _mode);
            if (dryRun)
                await RunNonQueryAsync(conn, "BEGIN", cancellationToken);
            else
                await BeginImmediateAsync(conn, cancellationToken);
            try
            {
                await RequireEpicAsync(conn, epicId, cancellationToken);
                var results = new List<PortfolioAssignmentResult>(members.Count);
                var resolved = new Dictionary<(PortfolioMemberKind, string), PortfolioAssignmentResult>();
                var schemaReady = false;
                foreach (var member in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (member.Kind is null)
                    {
                        results.Add(new(member, PortfolioAssignmentOutcome.Unknown, null));
                        continue;
                    }
                    var memberId = RequireText(member.MemberId
                        ?? throw new ArgumentException("A resolved member requires an id.", nameof(members)), nameof(member.MemberId));
                    var key = (member.Kind.Value, memberId);
                    if (resolved.TryGetValue(key, out var prior))
                    {
                        results.Add(prior with { Request = member });
                        continue;
                    }
                    var (table, column) = member.Kind.Value switch
                    {
                        PortfolioMemberKind.Goal => ("goal_epic_memberships", "goal_id"),
                        PortfolioMemberKind.BacklogItem => ("backlog_epic_memberships", "backlog_item_id"),
                        _ => throw new ArgumentOutOfRangeException(nameof(members), "Unknown portfolio member kind.")
                    };
                    var membership = await GetMembershipAsync(conn, table, column, memberId, cancellationToken);
                    var outcome = membership is null ? PortfolioAssignmentOutcome.Assigned
                        : membership.EpicId == epicId ? PortfolioAssignmentOutcome.AlreadyMember
                        : PortfolioAssignmentOutcome.MovedFrom;
                    if (outcome != PortfolioAssignmentOutcome.AlreadyMember)
                    {
                        var assignedBy = RequireText(actor, nameof(actor));
                        if (!dryRun)
                        {
                            if (!schemaReady)
                            {
                                EnsureMembershipSchema(conn);
                                schemaReady = true;
                            }
                            await UpsertMembershipAsync(conn, table, column, memberId, epicId, assignedBy, cancellationToken);
                            if (member.Kind == PortfolioMemberKind.BacklogItem && membership is not null)
                                EpicMembershipPlanReconciler.Reconcile(conn, memberId, membership.EpicId, epicId, null, assignedBy);
                        }
                    }
                    var result = new PortfolioAssignmentResult(member, outcome,
                        outcome == PortfolioAssignmentOutcome.MovedFrom ? membership!.EpicId : null);
                    results.Add(result);
                    resolved.Add(key, result);
                }
                await CommitAsync(conn, cancellationToken);
                return (IReadOnlyList<PortfolioAssignmentResult>)results;
            }
            catch
            {
                await RollbackQuietlyAsync(conn, CancellationToken.None);
                throw;
            }
        }, cancellationToken);
    }

    private async Task AssignMemberAsync(
        string table,
        string idColumn,
        string memberId,
        string epicId,
        string actor,
        CancellationToken cancellationToken,
        int? planAt = null)
    {
        await WithBusyRetryAsync(async () =>
        {
            await using var conn = OpenConnection();
            await BeginImmediateAsync(conn, cancellationToken);
            try
            {
                await RequireEpicAsync(conn, epicId, cancellationToken);
                var id = RequireText(memberId, nameof(memberId));
                var assignedBy = RequireText(actor, nameof(actor));
                var membership = await GetMembershipAsync(conn, table, idColumn, id, cancellationToken);
                var isSameEpic = membership?.EpicId == epicId;
                if (planAt is int position)
                    EpicMembershipPlanReconciler.ValidateDestination(conn, id, epicId, position, isSameEpic);

                if (!isSameEpic)
                {
                    EnsureMembershipSchema(conn);
                    await UpsertMembershipAsync(conn, table, idColumn, id, epicId, assignedBy, cancellationToken);
                    if (table == "backlog_epic_memberships")
                        EpicMembershipPlanReconciler.Reconcile(conn, id, membership?.EpicId, epicId, planAt, assignedBy);
                }
                await CommitAsync(conn, cancellationToken);
                return true;
            }
            catch
            {
                await RollbackQuietlyAsync(conn, CancellationToken.None);
                throw;
            }
        }, cancellationToken);
    }

    private static async Task UpsertMembershipAsync(SqliteConnection conn, string table, string idColumn,
        string memberId, string epicId, string actor, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {table} ({idColumn}, epic_id, created_at, created_by)
            VALUES ($member_id, $epic_id, $created_at, $created_by)
            ON CONFLICT({idColumn}) DO UPDATE SET
                epic_id = excluded.epic_id,
                created_at = excluded.created_at,
                created_by = excluded.created_by
            """;
        cmd.Parameters.AddWithValue("$member_id", memberId);
        cmd.Parameters.AddWithValue("$epic_id", epicId);
        cmd.Parameters.AddWithValue("$created_at", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$created_by", actor);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private void EnsureMembershipSchema(SqliteConnection conn)
    {
        var state = StoreSchemaVersions.Verify(conn, StoreSchemaRegistry.Portfolio);
        if (state == StoreSchemaState.Newer)
            throw SchemaSetupRequired(_dbPath, state);
        if (state != StoreSchemaState.Current)
            ApplySchema(conn);
    }

    public static void Setup(string dbPath)
    {
        var directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var conn = new SqliteConnection(CreateConnectionString(dbPath, SqliteOpenMode.ReadWriteCreate));
        conn.Open();
        RunNonQuery(conn, "PRAGMA journal_mode=WAL");
        RunNonQuery(conn, "PRAGMA busy_timeout=30000");
        RunNonQuery(conn, "PRAGMA foreign_keys=ON");
        RunNonQuery(conn, "BEGIN IMMEDIATE");
        try
        {
            ApplySchema(conn);
            RunNonQuery(conn, "COMMIT");
        }
        catch
        {
            RunNonQuery(conn, "ROLLBACK");
            throw;
        }
    }

    private static void ApplySchema(SqliteConnection conn)
    {
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS projects (
                id                TEXT PRIMARY KEY,
                title             TEXT NOT NULL,
                parent_project_id TEXT NULL,
                created_at        TEXT NOT NULL,
                created_by        TEXT NOT NULL,
                updated_at        TEXT NOT NULL,
                updated_by        TEXT NOT NULL,
                FOREIGN KEY(parent_project_id) REFERENCES projects(id) ON DELETE SET NULL
            )
            """);
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_projects_title ON projects(title COLLATE NOCASE)");
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS epics (
                id         TEXT PRIMARY KEY,
                title      TEXT NOT NULL,
                project_id TEXT NULL,
                created_at TEXT NOT NULL,
                created_by TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                updated_by TEXT NOT NULL,
                description TEXT NULL,
                FOREIGN KEY(project_id) REFERENCES projects(id) ON DELETE SET NULL
            )
            """);
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_epics_title ON epics(title COLLATE NOCASE)");
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_epics_project ON epics(project_id)");
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS goal_epic_memberships (
                goal_id    TEXT PRIMARY KEY,
                epic_id    TEXT NOT NULL,
                created_at TEXT NOT NULL,
                created_by TEXT NOT NULL,
                FOREIGN KEY(epic_id) REFERENCES epics(id) ON DELETE CASCADE
            )
            """);
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_goal_epic_memberships_epic ON goal_epic_memberships(epic_id)");
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS backlog_epic_memberships (
                backlog_item_id TEXT PRIMARY KEY,
                epic_id         TEXT NOT NULL,
                created_at      TEXT NOT NULL,
                created_by      TEXT NOT NULL,
                FOREIGN KEY(epic_id) REFERENCES epics(id) ON DELETE CASCADE
            )
            """);
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_backlog_epic_memberships_epic ON backlog_epic_memberships(epic_id)");
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS cluster_suggestions (
                id                    TEXT PRIMARY KEY,
                signal                TEXT NOT NULL,
                title                 TEXT NOT NULL,
                evidence              TEXT NOT NULL,
                goal_ids_json         TEXT NOT NULL,
                backlog_item_ids_json TEXT NOT NULL,
                created_at            TEXT NOT NULL
            )
            """);
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_cluster_suggestions_signal ON cluster_suggestions(signal, created_at)");
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS epic_plan_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                epic_id TEXT NOT NULL REFERENCES epics(id) ON DELETE CASCADE,
                position INTEGER NOT NULL CHECK(position > 0),
                kind TEXT NOT NULL CHECK(kind IN ('slice', 'step')),
                backlog_item_id TEXT NULL,
                text TEXT NULL,
                done INTEGER NOT NULL DEFAULT 0 CHECK(done IN (0, 1)),
                created_at TEXT NOT NULL,
                created_by TEXT NOT NULL,
                CHECK((kind = 'slice' AND backlog_item_id IS NOT NULL AND text IS NULL AND done = 0)
                   OR (kind = 'step' AND backlog_item_id IS NULL AND text IS NOT NULL))
            )
            """);
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_epic_plan_items_epic ON epic_plan_items(epic_id, position)");
        RunNonQuery(conn, "CREATE UNIQUE INDEX IF NOT EXISTS ux_epic_plan_items_slice ON epic_plan_items(epic_id, backlog_item_id) WHERE backlog_item_id IS NOT NULL");
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS epic_decisions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                epic_id TEXT NOT NULL REFERENCES epics(id) ON DELETE CASCADE,
                decided_at TEXT NOT NULL,
                text TEXT NOT NULL,
                decided_by TEXT NULL
            )
            """);
        RunNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_epic_decisions_epic ON epic_decisions(epic_id)");
        var hasDescription = false;
        var hasBar = false;
        var hasProgram = false;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(epics)";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                hasDescription |= reader.GetString(1).Equals("description", StringComparison.OrdinalIgnoreCase);
                hasProgram |= reader.GetString(1).Equals("program", StringComparison.OrdinalIgnoreCase);
                hasBar |= reader.GetString(1).Equals("bar", StringComparison.OrdinalIgnoreCase);
            }
        }
        if (!hasDescription)
            RunNonQuery(conn, "ALTER TABLE epics ADD COLUMN description TEXT NULL");
        if (!hasBar)
            RunNonQuery(conn, "ALTER TABLE epics ADD COLUMN bar TEXT NULL");
        if (!hasProgram)
            RunNonQuery(conn, "ALTER TABLE epics ADD COLUMN program INTEGER NOT NULL DEFAULT 0");
        RunNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS epic_outcome_revisions (
                epic_id TEXT NOT NULL REFERENCES epics(id), version INTEGER NOT NULL CHECK(version > 0),
                payload_json TEXT NOT NULL, PRIMARY KEY(epic_id, version));
            CREATE TABLE IF NOT EXISTS epic_outcome_observations (
                epic_id TEXT NOT NULL, bar_version INTEGER NOT NULL, requirement_id TEXT NOT NULL,
                sequence INTEGER NOT NULL CHECK(sequence > 0), receipt_id TEXT NOT NULL UNIQUE,
                payload_json TEXT NOT NULL,
                PRIMARY KEY(epic_id, bar_version, requirement_id, sequence),
                FOREIGN KEY(epic_id, bar_version) REFERENCES epic_outcome_revisions(epic_id, version));
            CREATE TABLE IF NOT EXISTS epic_outcome_applied_requests (
                request_id TEXT PRIMARY KEY, epic_id TEXT NOT NULL REFERENCES epics(id),
                request_hash TEXT NOT NULL);
            """);
        StoreSchemaVersions.UpgradeToCurrent(conn, StoreSchemaRegistry.Portfolio);
    }

    private SqliteConnection OpenConnection() => OpenConnection(_mode);

    private SqliteConnection OpenConnection(SqliteOpenMode mode)
    {
        var conn = new SqliteConnection(CreateConnectionString(_dbPath, mode));
        conn.Open();
        RunNonQuery(conn, "PRAGMA busy_timeout=30000");
        RunNonQuery(conn, "PRAGMA foreign_keys=ON");
        return conn;
    }

    private static async Task BeginImmediateAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await RunNonQueryAsync(conn, "PRAGMA busy_timeout=30000", cancellationToken);
        await RunNonQueryAsync(conn, "PRAGMA foreign_keys=ON", cancellationToken);
        await RunNonQueryAsync(conn, "BEGIN IMMEDIATE", cancellationToken);
    }

    private static Task CommitAsync(SqliteConnection conn, CancellationToken cancellationToken) =>
        RunNonQueryAsync(conn, "COMMIT", cancellationToken);

    private static async Task RollbackQuietlyAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        try { await RunNonQueryAsync(conn, "ROLLBACK", cancellationToken); } catch { }
    }

    private static async Task<PortfolioMembership?> GetMembershipAsync(
        SqliteConnection conn,
        string table,
        string idColumn,
        string id,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT e.id, e.title, p.id, p.title
            FROM {table} m
            JOIN epics e ON e.id = m.epic_id
            LEFT JOIN projects p ON p.id = e.project_id
            WHERE m.{idColumn} = $id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PortfolioMembership(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3))
            : null;
    }

    private static async Task<Dictionary<string, string>> LoadMembershipsAsync(SqliteConnection conn, string table, string idColumn, CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"SELECT {idColumn}, epic_id FROM {table}";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results[reader.GetString(0)] = reader.GetString(1);
        return results;
    }

    private static async Task LoadEpicMembersAsync(
        SqliteConnection conn,
        ICollection<PortfolioEpicMember> members,
        string epicId,
        PortfolioMemberKind kind,
        string table,
        string idColumn,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {idColumn}, created_at, created_by FROM {table} WHERE epic_id = $epic_id ORDER BY {idColumn}";
        cmd.Parameters.AddWithValue("$epic_id", epicId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            members.Add(new PortfolioEpicMember(
                epicId,
                kind,
                reader.GetString(0),
                DateTimeOffset.Parse(reader.GetString(1)),
                reader.GetString(2)));
        }
    }

    private static async Task<IReadOnlyList<PortfolioProject>> LoadProjectsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var projects = new List<PortfolioProject>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, parent_project_id, created_at, created_by, updated_at, updated_by FROM projects";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            projects.Add(ReadProject(reader));
        return projects;
    }

    private static async Task<IReadOnlyList<PortfolioEpic>> LoadEpicsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var epics = new List<PortfolioEpic>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, project_id, created_at, created_by, updated_at, updated_by, description, program FROM epics";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            epics.Add(ReadEpic(reader));
        return epics;
    }

    private static async Task<PortfolioEpic?> ResolveEpicAsync(SqliteConnection conn, string idOrTitle,
        CancellationToken cancellationToken, bool includeDescription = true)
    {
        var matches = new List<PortfolioEpic>();
        await using var cmd = conn.CreateCommand();
        // Membership lookup also works on older stores that predate the description column.
        var description = includeDescription ? "description" : "NULL";
        cmd.CommandText = $"""
            SELECT id, title, project_id, created_at, created_by, updated_at, updated_by, {description}, {(includeDescription ? "program" : "0")}
            FROM epics
            WHERE id LIKE $prefix OR title = $title COLLATE NOCASE
            ORDER BY CASE WHEN title = $title COLLATE NOCASE THEN 0 ELSE 1 END, title COLLATE NOCASE
            LIMIT 2
            """;
        cmd.Parameters.AddWithValue("$prefix", idOrTitle + "%");
        cmd.Parameters.AddWithValue("$title", idOrTitle);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            matches.Add(ReadEpic(reader));
        return ResolveSingle(matches, idOrTitle, "Epic");
    }

    private static async Task<PortfolioProject?> ResolveProjectAsync(SqliteConnection conn, string idOrTitle, CancellationToken cancellationToken)
    {
        var matches = new List<PortfolioProject>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, parent_project_id, created_at, created_by, updated_at, updated_by
            FROM projects
            WHERE id LIKE $prefix OR title = $title COLLATE NOCASE
            ORDER BY CASE WHEN title = $title COLLATE NOCASE THEN 0 ELSE 1 END, title COLLATE NOCASE
            LIMIT 2
            """;
        cmd.Parameters.AddWithValue("$prefix", idOrTitle + "%");
        cmd.Parameters.AddWithValue("$title", idOrTitle);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            matches.Add(ReadProject(reader));
        return ResolveSingle(matches, idOrTitle, "Project");
    }

    private static T? ResolveSingle<T>(IReadOnlyList<T> matches, string value, string label) =>
        matches.Count switch
        {
            0 => default,
            1 => matches[0],
            _ => throw new InvalidOperationException($"{label} '{value}' is ambiguous.")
        };

    private static async Task RequireProjectAsync(SqliteConnection conn, string projectId, CancellationToken cancellationToken)
    {
        if (await ResolveProjectAsync(conn, projectId, cancellationToken) is null)
            throw new InvalidOperationException($"Project '{projectId}' was not found.");
    }

    private static async Task RequireEpicAsync(SqliteConnection conn, string epicId, CancellationToken cancellationToken)
    {
        if (await ResolveEpicAsync(conn, epicId, cancellationToken, includeDescription: false) is null)
            throw new InvalidOperationException($"Epic '{epicId}' was not found.");
    }

    private static async Task InsertProjectAsync(SqliteConnection conn, PortfolioProject project, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO projects (id, title, parent_project_id, created_at, created_by, updated_at, updated_by)
            VALUES ($id, $title, $parent_project_id, $created_at, $created_by, $updated_at, $updated_by)
            """;
        cmd.Parameters.AddWithValue("$id", project.Id);
        cmd.Parameters.AddWithValue("$title", project.Title);
        cmd.Parameters.AddWithValue("$parent_project_id", (object?)project.ParentProjectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created_at", project.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$created_by", project.CreatedBy);
        cmd.Parameters.AddWithValue("$updated_at", project.UpdatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated_by", project.UpdatedBy);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertEpicAsync(SqliteConnection conn, PortfolioEpic epic, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO epics (id, title, project_id, created_at, created_by, updated_at, updated_by, description, program)
            VALUES ($id, $title, $project_id, $created_at, $created_by, $updated_at, $updated_by, $description, $program)
            """;
        cmd.Parameters.AddWithValue("$id", epic.Id);
        cmd.Parameters.AddWithValue("$title", epic.Title);
        cmd.Parameters.AddWithValue("$project_id", (object?)epic.ProjectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created_at", epic.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$created_by", epic.CreatedBy);
        cmd.Parameters.AddWithValue("$updated_at", epic.UpdatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated_by", epic.UpdatedBy);
        cmd.Parameters.AddWithValue("$program", epic.Program);
        cmd.Parameters.AddWithValue("$description", (object?)epic.Description ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertSuggestionAsync(SqliteConnection conn, PortfolioClusterSuggestion suggestion, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO cluster_suggestions (id, signal, title, evidence, goal_ids_json, backlog_item_ids_json, created_at)
            VALUES ($id, $signal, $title, $evidence, $goal_ids_json, $backlog_item_ids_json, $created_at)
            """;
        cmd.Parameters.AddWithValue("$id", suggestion.Id);
        cmd.Parameters.AddWithValue("$signal", suggestion.Signal);
        cmd.Parameters.AddWithValue("$title", suggestion.Title);
        cmd.Parameters.AddWithValue("$evidence", suggestion.Evidence);
        cmd.Parameters.AddWithValue("$goal_ids_json", JsonSerializer.Serialize(suggestion.GoalIds, JsonOptions));
        cmd.Parameters.AddWithValue("$backlog_item_ids_json", JsonSerializer.Serialize(suggestion.BacklogItemIds, JsonOptions));
        cmd.Parameters.AddWithValue("$created_at", suggestion.CreatedAt.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PortfolioProject ReadProject(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3)),
            reader.GetString(4),
            DateTimeOffset.Parse(reader.GetString(5)),
            reader.GetString(6));

    private static PortfolioEpic ReadEpic(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3)),
            reader.GetString(4),
            DateTimeOffset.Parse(reader.GetString(5)),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetInt64(8) != 0);

    private static string? NormalizeDescription(string? description) =>
        string.IsNullOrWhiteSpace(description) ? null : description.Trim();

    private static PortfolioClusterSuggestion ReadSuggestion(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            JsonSerializer.Deserialize<IReadOnlyList<string>>(reader.GetString(4), JsonOptions) ?? [],
            JsonSerializer.Deserialize<IReadOnlyList<string>>(reader.GetString(5), JsonOptions) ?? [],
            DateTimeOffset.Parse(reader.GetString(6)));

    private static DateTimeOffset? NewestTransitionAt(Goal goal) =>
        goal.Timeline.Count == 0 ? null : goal.Timeline.Max(evt => evt.OccurredAt);

    private static bool IsTransientLock(SqliteException ex) =>
        ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6;

    private static async Task<T> WithBusyRetryAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        var delayMs = 50;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (SqliteException ex) when (attempt < MaxBusyRetries && IsTransientLock(ex))
            {
                await Task.Delay(delayMs, ct);
                delayMs = Math.Min(delayMs * 2, 1000);
            }
        }
    }

    private static void RunNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static async Task RunNonQueryAsync(SqliteConnection conn, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string RequireText(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value cannot be empty.", parameterName);
        return value.Trim();
    }

    private static string? NormalizeId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

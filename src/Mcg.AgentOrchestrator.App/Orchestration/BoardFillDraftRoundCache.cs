namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BoardFillDraftRoundCache(ConductorBoardFillDraftStore store)
{
    private readonly object _gate = new();
    private Entry? _entry;
    private long _decodedPayloads;

    internal long DecodedPayloads => Interlocked.Read(ref _decodedPayloads);

    internal IReadOnlyList<BoardFillDraftRound> Read(bool newestFirst = false)
    {
        lock (_gate)
        {
            if (!File.Exists(store.DatabasePath))
            {
                _entry = null;
                return [];
            }

            var (version, rows) = ReadSnapshot();
            if (rows is not null)
            {
                if (_entry is { } previous && previous.Rows.AsSpan().SequenceEqual(rows))
                    _entry = previous with { Version = version };
                else
                    _entry = Decode(version, rows);
            }
            var entry = _entry ?? throw new InvalidOperationException("A board-fill cache hit requires a decoded snapshot.");
            return newestFirst ? entry.NewestFirst : entry.OldestFirst;
        }
    }

    private (StoreVersion? Version, StoredRound[]? Rows) ReadSnapshot()
    {
        // Prevent replacement while opening SQLite and checking its rollback-journal header on Windows.
        using var header = TryOpenHeader();
        using var connection = store.OpenRead();
        using var transaction = connection.BeginTransaction(deferred: true);

        StoreVersion? version = null;
        if (header is not null)
        {
            // Acquire SQLite's read lock before inspecting the header. Keep it through any payload read.
            using var pin = connection.CreateCommand();
            pin.Transaction = transaction;
            pin.CommandText = "SELECT 1 FROM board_fill_rounds LIMIT 1";
            pin.ExecuteScalar();
            version = TryReadVersion(header);
            if (version is not null && version == _entry?.Version) return (version, null);
        }

        // WAL commits can leave the main header unchanged. Exact row comparison also covers
        // filesystems where the header or a stable Windows file ID is unavailable.
        using var command = ConductorBoardFillDraftStore.CreateRoundRead(connection);
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        var rows = new List<StoredRound>();
        while (reader.Read()) rows.Add(new(reader.GetInt64(0), reader.GetString(1)));
        return (version, rows.ToArray());
    }

    private FileStream? TryOpenHeader()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return new(store.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static StoreVersion? TryReadVersion(FileStream header)
    {
        try
        {
            Span<byte> bytes = stackalloc byte[100];
            header.ReadExactly(bytes);
            // Bytes 18 and 19 are SQLite's write/read format versions. Version 1 is rollback mode.
            // The rollback header includes the commit change counter at bytes 24–27.
            if (bytes[18] != 1 || bytes[19] != 1 ||
                PanelProducerWindowsIdentity.ReadExtended(header.SafeFileHandle) is not { } identity)
                return null;
            return new(identity, File.GetCreationTimeUtc(header.SafeFileHandle), Convert.ToHexString(bytes));
        }
        catch (IOException) { return null; }
    }

    private Entry Decode(StoreVersion? version, StoredRound[] rows)
    {
        var oldestFirst = new BoardFillDraftRound[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            Interlocked.Increment(ref _decodedPayloads);
            oldestFirst[i] = Freeze(ConductorBoardFillDraftStore.DecodeRound(rows[i].Payload));
        }
        var newestFirst = Enumerable.Range(0, rows.Length).OrderByDescending(i => rows[i].RowId)
            .Select(i => oldestFirst[i]).ToArray();
        return new(version, rows, Array.AsReadOnly(oldestFirst), Array.AsReadOnly(newestFirst));
    }

    private static BoardFillDraftRound Freeze(BoardFillDraftRound round) => round with
    {
        Checks = ReadOnly(round.Checks)!,
        Assessment = round.Assessment is { } assessment ? assessment with
        {
            Verification = assessment.Verification is { } verification
                ? verification with { Verdicts = ReadOnly(verification.Verdicts)! } : null!,
            PreflightChecks = ReadOnly(assessment.PreflightChecks)!,
            Scope = assessment.Scope is { } scope ? scope with { Depends = ReadOnly(scope.Depends)! } : null!,
            FailingReasons = ReadOnly(assessment.FailingReasons)!
        } : null,
        Filings = round.Filings is { } filings ? Array.AsReadOnly(filings.Select(filing => filing is null ? null! : filing with
        {
            Dependencies = ReadOnly(filing.Dependencies)
        }).ToArray()) : null,
        HeldPaths = ReadOnly(round.HeldPaths),
        FirstPassFailingReasons = ReadOnly(round.FirstPassFailingReasons)
    };

    private static IReadOnlyList<T>? ReadOnly<T>(IReadOnlyList<T>? values) => values switch
    {
        null => null,
        List<T> list => list.AsReadOnly(),
        _ => Array.AsReadOnly(values.ToArray())
    };

    private readonly record struct StoreVersion(PanelProducerWindowsIdentity Identity, DateTime CreatedAt, string Header);
    private readonly record struct StoredRound(long RowId, string Payload);
    private sealed record Entry(StoreVersion? Version, StoredRound[] Rows,
        IReadOnlyList<BoardFillDraftRound> OldestFirst, IReadOnlyList<BoardFillDraftRound> NewestFirst);
}

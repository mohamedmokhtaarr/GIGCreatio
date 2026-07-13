using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using OracleCdcReader.Models;

namespace OracleCdcReader.Services;

public sealed class LogMinerService(
    IConfiguration configuration,
    ILogger<LogMinerService> logger)
{
    private readonly string _connectionString = configuration["Oracle:ConnectionString"]
        ?? throw new InvalidOperationException("Oracle:ConnectionString is not configured in appsettings.json");
    // Container the session must be in for LogMiner to see the right redo. Empty/null = leave session as-is.
    private readonly string? _container = configuration["Oracle:Container"] ?? "CDB$ROOT";
    // Schema owner and table names to monitor, from appsettings.json.
    private readonly string _schemaOwner = configuration["Oracle:SchemaOwner"]
        ?? throw new InvalidOperationException("Oracle:SchemaOwner is not configured in appsettings.json");
    private readonly string[] _tables = configuration.GetSection("Oracle:Tables").Get<string[]>() is { Length: > 0 } tables
        ? tables
        : throw new InvalidOperationException("Oracle:Tables is not configured (expected a non-empty array) in appsettings.json");
    private readonly ILogger<LogMinerService> _logger = logger;


    private async Task<OracleConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new OracleConnection(_connectionString);
        await conn.OpenAsync(ct);

        if (!string.IsNullOrWhiteSpace(_container))
        {
            await using var cmd = conn.CreateCommand();
            // Container name is config-controlled (not user input) so direct interpolation is safe;
            // bind variables aren't allowed in ALTER SESSION DDL anyway.
            cmd.CommandText = $"ALTER SESSION SET CONTAINER = {_container}";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT SYS_CONTEXT('USERENV','CON_NAME') FROM DUAL";
            var actual = (string?)await cmd.ExecuteScalarAsync(ct);
            _logger.LogDebug("Connection opened — current CON_NAME = {ConName} (requested: {Requested})",
                actual ?? "(null)", _container ?? "(none)");
        }

        return conn;
    }

    public async Task<long> GetCurrentScnAsync(CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CURRENT_SCN FROM V$DATABASE";

        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result);
    }

    public async IAsyncEnumerable<CdcChangeEvent> ReadChangesAsync(
        long startScn,
        long endScn,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var conn = await OpenConnectionAsync(ct);

        bool logFilesAdded = false;

        try
        {
            // Step 1: Add archived + online redo log files covering [startScn, endScn]
            await AddLogFilesAsync(conn, startScn, endScn, ct);
            logFilesAdded = true;

            // Step 2: Start LogMiner session
            await StartLogMinerAsync(conn, startScn, endScn, ct);

            // Diagnostic: log distinct owners/tables visible in this SCN range
            await using (var diag = conn.CreateCommand())
            {
                // Diagnostic uses the SAME filter as the real query, so we only
                // surface activity on tables we monitor and stay quiet about everything else.
                string diagPredicate = BuildMonitoredTablesPredicate(diag);
                diag.CommandText = $"""
                    SELECT SEG_OWNER, TABLE_NAME, OPERATION, COUNT(*) AS CNT
                    FROM V$LOGMNR_CONTENTS
                    WHERE {diagPredicate}
                      AND OPERATION IN ('INSERT', 'UPDATE', 'DELETE')
                    GROUP BY SEG_OWNER, TABLE_NAME, OPERATION
                    """;
                await using var diagReader = await diag.ExecuteReaderAsync(ct);
                bool hasRows = false;
                while (await diagReader.ReadAsync(ct))
                {
                    hasRows = true;
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        string owner = diagReader.GetString(0);
                        string table = diagReader.GetString(1);
                        string op    = diagReader.GetString(2);
                        int    count = diagReader.GetInt32(3);
                        _logger.LogDebug("LogMiner content: {Owner}.{Table} — {Op} x{Count}", owner, table, op, count);
                    }
                }
                if (!hasRows)
                {
                    _logger.LogDebug("No DML on monitored tables for SCN range [{Start}, {End}]", startScn, endScn);
                }
            }

            // Step 3: Query V$LOGMNR_CONTENTS
            await using var cmd = conn.CreateCommand();
            string predicate = BuildMonitoredTablesPredicate(cmd);
            cmd.CommandText = $"""
                SELECT SCN, TIMESTAMP, OPERATION, SEG_OWNER || '.' || TABLE_NAME AS TABLE_NAME,
                       SQL_REDO, SQL_UNDO, XIDUSN || XIDSLT || XIDSQN AS TXN_ID
                FROM V$LOGMNR_CONTENTS
                WHERE {predicate}
                  AND OPERATION IN ('INSERT', 'UPDATE', 'DELETE')
                ORDER BY SCN
                """;

            await using var reader = await cmd.ExecuteReaderAsync(ct);

            while (await reader.ReadAsync(ct))
            {
                yield return new CdcChangeEvent(
                    Scn: reader.GetInt64(0),
                    Timestamp: reader.GetDateTime(1),
                    Operation: reader.GetString(2),
                    TableName: reader.GetString(3),
                    SqlRedo: reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    SqlUndo: reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    TransactionId: reader.IsDBNull(6) ? string.Empty : reader.GetString(6));
            }
        }
        finally
        {
            // Always end LogMiner session — even if START_LOGMNR was never reached,
            // files may have been added and must be cleaned up.
            if (logFilesAdded)
            {
                await EndLogMinerSafelyAsync(conn);
            }
        }
    }

    // Builds the "monitored schema + tables" WHERE fragment and binds its parameters onto <paramref name="cmd"/>.
    // Parameters are added in the same order they appear in the fragment so positional binding (the provider default)
    // resolves correctly. The fragment must be the first predicate placed in the command's WHERE clause.
    private string BuildMonitoredTablesPredicate(OracleCommand cmd)
    {
        cmd.Parameters.Add(new OracleParameter("segOwner", _schemaOwner.ToUpperInvariant()));

        var placeholders = new string[_tables.Length];
        for (int i = 0; i < _tables.Length; i++)
        {
            string name = "tbl" + i;
            placeholders[i] = ":" + name;
            cmd.Parameters.Add(new OracleParameter(name, _tables[i]));
        }

        return $"UPPER(SEG_OWNER) = :segOwner AND TABLE_NAME IN ({string.Join(", ", placeholders)})";
    }

    private async Task AddLogFilesAsync(OracleConnection conn, long startScn, long endScn, CancellationToken ct)
    {
        // Always end any lingering LogMiner session first so that stale file
        // registrations (e.g. from a previously crashed cycle) don't cause
        // ORA-01290 when ADD_LOGFILE with NEW tries to clear the old list.
        await EndLogMinerSafelyAsync(conn);

        var seen     = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var logFiles = new List<string>();

        static string Normalize(string p) => p?.Trim() ?? string.Empty;

        // Archived logs first — these cover historical SCN ranges that have already
        // been rotated out of the online redo log ring.
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT NAME
                FROM V$ARCHIVED_LOG
                WHERE STANDBY_DEST = 'NO'
                  AND STATUS = 'A'
                  AND FIRST_CHANGE# <= :endScn
                  AND NEXT_CHANGE# > :startScn
                ORDER BY FIRST_CHANGE#
                """;
            cmd.Parameters.Add(new OracleParameter("endScn", endScn));
            cmd.Parameters.Add(new OracleParameter("startScn", startScn));

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0)) continue;
                string path = Normalize(reader.GetString(0));
                if (path.Length > 0 && seen.Add(path)) logFiles.Add(path);
            }
        }

        int archivedCount = logFiles.Count;

        // Online redo logs cover the tail of the range (current/recent activity).
        // Skip any path already added from V$ARCHIVED_LOG to avoid ORA-01289.
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT DISTINCT MEMBER FROM V$LOGFILE ORDER BY MEMBER";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(0)) continue;
                string path = Normalize(reader.GetString(0));
                if (path.Length > 0 && seen.Add(path)) logFiles.Add(path);
            }
        }

        if (logFiles.Count == 0)
            throw new InvalidOperationException("No redo log files found in V$ARCHIVED_LOG or V$LOGFILE");

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            for (int i = 0; i < logFiles.Count; i++)
                _logger.LogDebug("Candidate logfile [{Index}] ({Source}): {Path}",
                    i, i < archivedCount ? "archived" : "online", logFiles[i]);
        }

        int addedCount = 0;
        bool firstAdded = false;

        for (int i = 0; i < logFiles.Count; i++)
        {
            await using var cmd = conn.CreateCommand();

            // First successful ADD uses NEW (clears any list and sets this as the only entry),
            // subsequent ADDs use ADDFILE. Resolve the constants on the server side.
            string optionExpr = !firstAdded ? "DBMS_LOGMNR.NEW" : "DBMS_LOGMNR.ADDFILE";
            cmd.CommandText = $"BEGIN DBMS_LOGMNR.ADD_LOGFILE(LOGFILENAME => :logfile, OPTIONS => {optionExpr}); END;";
            cmd.Parameters.Add(new OracleParameter("logfile", logFiles[i]));

            try
            {
                await cmd.ExecuteNonQueryAsync(ct);
                firstAdded = true;
                addedCount++;
            }
            catch (OracleException ex) when (ex.Number == 1289)
            {
                // ORA-01289: cannot add duplicate logfile — Oracle considers this path
                // equivalent to one already registered (e.g. archived dest pointing at the
                // same physical file as an online redo log). Safe to skip.
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("Skipping duplicate logfile {Path} (ORA-01289)", logFiles[i]);
            }
        }

        if (addedCount == 0)
            throw new InvalidOperationException("LogMiner: every candidate logfile was rejected as a duplicate");

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            int totalCount  = logFiles.Count;
            int onlineCount = totalCount - archivedCount;
            _logger.LogDebug("LogMiner: registered {Added} of {Total} candidate logfiles ({Archived} archived + {Online} online before dedup)",
                addedCount, totalCount, archivedCount, onlineCount);
        }
    }

    private async Task StartLogMinerAsync(OracleConnection conn, long startScn, long endScn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();

        // Reference DBMS_LOGMNR option constants by name on the server so we don't
        // depend on numeric values that vary across Oracle versions.
        cmd.CommandText = """
            BEGIN
                DBMS_LOGMNR.START_LOGMNR(
                    STARTSCN => :startScn,
                    ENDSCN   => :endScn,
                    OPTIONS  => DBMS_LOGMNR.DICT_FROM_ONLINE_CATALOG
                              + DBMS_LOGMNR.COMMITTED_DATA_ONLY
                              + DBMS_LOGMNR.NO_ROWID_IN_STMT
                );
            END;
            """;

        cmd.Parameters.Add(new OracleParameter("startScn", startScn));
        cmd.Parameters.Add(new OracleParameter("endScn", endScn));

        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogDebug("LogMiner session started — SCN range [{Start}, {End}]", startScn, endScn);
    }

    private async Task EndLogMinerSafelyAsync(OracleConnection conn)
    {
        try
        {
            if (conn.State == System.Data.ConnectionState.Open)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "BEGIN DBMS_LOGMNR.END_LOGMNR; END;";
                await cmd.ExecuteNonQueryAsync();

                _logger.LogDebug("LogMiner session ended");
            }
        }
        catch (OracleException ex) when (ex.Number == 1307)
        {
            // ORA-01307: no LogMiner session is currently active — expected on first call
            _logger.LogDebug("No active LogMiner session to end (ORA-01307)");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to end LogMiner session");
        }
    }

    // Best-effort heads-up (logged once at startup): warns if a monitored table lacks ALL-column
    // supplemental logging, in which case the 'Unchanged' fields will only carry key columns.
    // Never throws — a failed check must not block the reader from running.
    public async Task WarnIfSupplementalLoggingMissingAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await OpenConnectionAsync(ct);

            // Database-wide ALL-column logging covers every table, so no per-table group is needed.
            await using (var dbCmd = conn.CreateCommand())
            {
                dbCmd.CommandText = "SELECT SUPPLEMENTAL_LOG_DATA_ALL FROM V$DATABASE";
                var dbAll = (string?)await dbCmd.ExecuteScalarAsync(ct);
                if (string.Equals(dbAll, "YES", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation(
                        "Supplemental logging: database-wide ALL-column logging is ON — unchanged fields will be complete");
                    return;
                }
            }

            var covered = await GetTablesWithAllColumnLoggingAsync(conn, ct);

            foreach (var table in _tables)
            {
                if (covered.Contains(table))
                {
                    _logger.LogDebug("Supplemental logging OK for {Owner}.{Table}", _schemaOwner, table);
                }
                else
                {
                    _logger.LogWarning(
                        "Supplemental logging NOT enabled for {Owner}.{Table} — 'Unchanged' fields will be incomplete " +
                        "(key columns only). To fix, run as SYSDBA: " +
                        "ALTER TABLE {Owner}.{Table} ADD SUPPLEMENTAL LOG DATA (ALL) COLUMNS;",
                        _schemaOwner, table, _schemaOwner, table);
                }
            }
        }
        catch (Exception ex)
        {
            // Diagnostic only — never block startup on this check.
            _logger.LogDebug(ex, "Could not verify supplemental logging status; continuing");
        }
    }

    // Returns the monitored tables that have an ALL COLUMN LOGGING supplemental log group.
    private async Task<HashSet<string>> GetTablesWithAllColumnLoggingAsync(OracleConnection conn, CancellationToken ct)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // CDB_LOG_GROUPS spans all PDBs when connected to CDB$ROOT as a common user; fall back to
        // DBA_LOG_GROUPS on databases where the CDB_ view isn't available (ORA-00942).
        foreach (var view in new[] { "CDB_LOG_GROUPS", "DBA_LOG_GROUPS" })
        {
            try
            {
                await using var cmd = conn.CreateCommand();

                // Params added in the order they appear in the SQL so positional binding resolves correctly.
                cmd.Parameters.Add(new OracleParameter("owner", _schemaOwner.ToUpperInvariant()));
                var placeholders = new string[_tables.Length];
                for (int i = 0; i < _tables.Length; i++)
                {
                    string name = "tbl" + i;
                    placeholders[i] = ":" + name;
                    cmd.Parameters.Add(new OracleParameter(name, _tables[i]));
                }

                cmd.CommandText = $"""
                    SELECT TABLE_NAME
                    FROM {view}
                    WHERE UPPER(OWNER) = :owner
                      AND LOG_GROUP_TYPE = 'ALL COLUMN LOGGING'
                      AND TABLE_NAME IN ({string.Join(", ", placeholders)})
                    """;

                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    if (!reader.IsDBNull(0)) covered.Add(reader.GetString(0));

                return covered; // this view worked
            }
            catch (OracleException ex) when (ex.Number == 942)
            {
                // ORA-00942: this view isn't available — try the next candidate.
            }
        }

        return covered;
    }

    public bool IsRecoverableOracleError(OracleException ex)
    {
        // ORA-01284: file ... cannot be opened
        // ORA-00942: table or view does not exist
        return ex.Number == 1284 || ex.Number == 942;
    }
}

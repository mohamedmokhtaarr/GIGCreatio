using System.Text.Json;
using Microsoft.Extensions.Logging;
using OracleCdcReader.Configuration;
using OracleCdcReader.Models;

namespace OracleCdcReader.Services;

public sealed class CreatioMembersSyncService
{
    private readonly CreatioDataServiceClient _dataService;
    private readonly CreatioAuthService _auth;
    private readonly SyncSettings _sync;
    private readonly ILogger<CreatioMembersSyncService> _logger;

    public CreatioMembersSyncService(
        CreatioDataServiceClient dataService,
        CreatioAuthService auth,
        SyncSettings sync,
        ILogger<CreatioMembersSyncService> logger)
    {
        _dataService = dataService;
        _auth = auth;
        _sync = sync;
        _logger = logger;
    }

    public async Task EnsureLoggedInAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_auth.GetCsrfToken()))
        {
            await _auth.LoginAsync(ct);
            _logger.LogInformation("Logged in to Creatio.");
        }
    }

    public async Task SyncChangeAsync(
        string operation,
        ParsedChange parsed,
        CancellationToken ct)
    {
        if (!_sync.Enabled)
        {
            return;
        }

        await EnsureLoggedInAsync(ct);

        switch (operation.Trim().ToUpperInvariant())
        {
            case "INSERT":
                await CreateMemberAsync(parsed.NewValues, ct);
                break;
            case "UPDATE":
                await UpdateMemberAsync(parsed, ct);
                break;
            case "DELETE":
                await DeleteMemberAsync(parsed.OldValues, ct);
                break;
            default:
                _logger.LogWarning("Unsupported operation for Creatio sync: {Operation}", operation);
                break;
        }
    }

    private async Task CreateMemberAsync(
        IReadOnlyDictionary<string, string?> oracleValues,
        CancellationToken ct)
    {
        var payload = MapOracleToCreatio(oracleValues);
        if (payload.Count == 0)
        {
            throw new InvalidOperationException("INSERT has no mapped columns to send to Creatio.");
        }

        ApplyContactDefaults(payload);

        var asrId = GetOracleMatchValue(oracleValues);
        if (!string.IsNullOrWhiteSpace(asrId))
        {
            var existing = await FindMemberAsync(asrId, ct);
            if (existing is not null)
            {
                var creatioId = existing.Value.GetProperty("Id").GetGuid();
                await _dataService.UpdateByIdAsync(_sync.SchemaName, creatioId, payload, ct);
                _logger.LogInformation(
                    "Creatio INSERT upserted as UPDATE for {MatchColumn}={AsrId} (Id={CreatioId})",
                    _sync.OracleMatchColumn,
                    asrId,
                    creatioId);
                return;
            }
        }

        await _dataService.InsertAsync(_sync.SchemaName, payload, ct);

        _logger.LogInformation(
            "Creatio INSERT success for {MatchColumn}={AsrId}",
            _sync.OracleMatchColumn,
            asrId ?? "(unknown)");
    }

    private static void ApplyContactDefaults(Dictionary<string, object?> payload)
    {
        if (!payload.ContainsKey("Name") &&
            payload.TryGetValue("UsrINSURED_FST_NAME", out var firstName) &&
            firstName is string name &&
            !string.IsNullOrWhiteSpace(name))
        {
            payload["Name"] = name;
        }
    }

    private async Task UpdateMemberAsync(ParsedChange parsed, CancellationToken ct)
    {
        var rowImage = MergeRowImage(parsed);
        var asrId = GetOracleMatchValue(rowImage);
        if (string.IsNullOrWhiteSpace(asrId))
        {
            throw new InvalidOperationException(
                $"UPDATE is missing {_sync.OracleMatchColumn} — cannot find Creatio member.");
        }

        var payload = MapOracleToCreatio(parsed.NewValues);
        if (payload.Count == 0)
        {
            _logger.LogDebug(
                "UPDATE for {MatchColumn}={AsrId} has no mapped changed columns — skipping Creatio update.",
                _sync.OracleMatchColumn,
                asrId);
            return;
        }

        var member = await FindMemberAsync(asrId, ct);
        if (member is null)
        {
            throw new InvalidOperationException(
                $"Creatio member not found for {_sync.CreatioMatchField}={asrId}");
        }

        var creatioId = member.Value.GetProperty("Id").GetGuid();
        await _dataService.UpdateByIdAsync(_sync.SchemaName, creatioId, payload, ct);

        _logger.LogInformation(
            "Creatio UPDATE success for {MatchColumn}={AsrId} (Id={CreatioId}) — fields: {Fields}",
            _sync.OracleMatchColumn,
            asrId,
            creatioId,
            string.Join(", ", payload.Keys));
    }

    private async Task DeleteMemberAsync(
        IReadOnlyDictionary<string, string?> oracleValues,
        CancellationToken ct)
    {
        var asrId = GetOracleMatchValue(oracleValues);
        if (string.IsNullOrWhiteSpace(asrId))
        {
            throw new InvalidOperationException(
                $"DELETE is missing {_sync.OracleMatchColumn} — cannot find Creatio member.");
        }

        var member = await FindMemberAsync(asrId, ct);
        if (member is null)
        {
            _logger.LogWarning(
                "Creatio member not found for DELETE — {MatchField}={AsrId}",
                _sync.CreatioMatchField,
                asrId);
            return;
        }

        var creatioId = member.Value.GetProperty("Id").GetGuid();
        await _dataService.DeleteByIdAsync(_sync.SchemaName, creatioId, ct);

        _logger.LogInformation(
            "Creatio DELETE success for {MatchColumn}={AsrId} (Id={CreatioId})",
            _sync.OracleMatchColumn,
            asrId,
            creatioId);
    }

    private async Task<JsonElement?> FindMemberAsync(string asrId, CancellationToken ct)
    {
        var selectFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Id", _sync.CreatioMatchField };
        foreach (var creatioField in _sync.FieldMap.Values)
        {
            selectFields.Add(creatioField);
        }

        return await _dataService.SelectByFieldAsync(
            _sync.SchemaName, 
            _sync.CreatioMatchField,
            asrId,
            selectFields,
            ct);
    }

    private Dictionary<string, object?> MapOracleToCreatio(IReadOnlyDictionary<string, string?> oracleValues)
    {
        var payload = new Dictionary<string, object?>();

        foreach (var (oracleColumn, creatioField) in _sync.FieldMap)
        {
            if (!oracleValues.TryGetValue(oracleColumn, out var value))
            {
                continue;
            }

            if (string.Equals(oracleColumn, _sync.OracleMatchColumn, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            payload[creatioField] = value;
        }

        return payload;
    }

    private string? GetOracleMatchValue(IReadOnlyDictionary<string, string?> values)
    {
        return values.TryGetValue(_sync.OracleMatchColumn, out var value) ? value : null;
    }

    private static Dictionary<string, string?> MergeRowImage(ParsedChange parsed)
    {
        var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var kvp in parsed.UnchangedValues)
        {
            row[kvp.Key] = kvp.Value;
        }

        foreach (var kvp in parsed.OldValues)
        {
            row[kvp.Key] = kvp.Value;
        }

        foreach (var kvp in parsed.NewValues)
        {
            row[kvp.Key] = kvp.Value;
        }

        return row;
    }
}

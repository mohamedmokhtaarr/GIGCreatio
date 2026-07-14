using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using OracleCdcReader.Composition;
using OracleCdcReader.Configuration;
using OracleCdcReader.Services;

var builder = Host.CreateApplicationBuilder(args);

builder.Configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);

builder.Logging.AddConsole();

builder.Services.AddSingleton<CheckpointService>();
builder.Services.AddSingleton<ChangeWriter>();
builder.Services.AddSingleton<LogMinerService>();
builder.Services.AddSingleton(sp => CreatioServiceFactory.CreateSyncService(
    sp.GetRequiredService<IConfiguration>(),
    sp));
builder.Services.AddHostedService<CdcWorker>();

var host = builder.Build();
await host.RunAsync();

sealed class CdcWorker : BackgroundService
{
    private readonly LogMinerService _logMiner;
    private readonly CheckpointService _checkpoint;
    private readonly ChangeWriter _writer;
    private readonly CreatioMembersSyncService _creatioSync;
    private readonly SyncSettings _syncSettings;
    private readonly ILogger<CdcWorker> _logger;
    private readonly int _pollIntervalSeconds;

    public CdcWorker(
        LogMinerService logMiner,
        CheckpointService checkpoint,
        ChangeWriter writer,
        CreatioMembersSyncService creatioSync,
        IConfiguration configuration,
        ILogger<CdcWorker> logger)
    {
        _logMiner = logMiner;
        _checkpoint = checkpoint;
        _writer = writer;
        _creatioSync = creatioSync;
        _syncSettings = configuration.GetSection(SyncSettings.SectionName).Get<SyncSettings>() ?? new SyncSettings();
        _logger = logger;
        _pollIntervalSeconds = configuration.GetValue("Polling:IntervalSeconds", 3);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OracleCdcReader started — polling every {Interval}s", _pollIntervalSeconds);

        if (_syncSettings.Enabled)
        {
            try
            {
                await _creatioSync.EnsureLoggedInAsync(stoppingToken);
                _logger.LogInformation(
                    "Creatio sync enabled — schema: {Schema}, match: {OracleCol} → {CreatioField}",
                    _syncSettings.SchemaName,
                    _syncSettings.OracleMatchColumn,
                    _syncSettings.CreatioMatchField);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Creatio login failed at startup — sync will retry on first change");
            }
        }

        await _logMiner.WarnIfSupplementalLoggingMissingAsync(stoppingToken);

        int backoffSeconds = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken);
                backoffSeconds = 0;
                await Task.Delay(TimeSpan.FromSeconds(_pollIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OracleException ex) when (_logMiner.IsRecoverableOracleError(ex))
            {
                _logger.LogWarning("Recoverable Oracle error (ORA-{Number}): {Message}", ex.Number, ex.Message);
                await _writer.WriteErrorAsync($"ORA-{ex.Number:D5}: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(_pollIntervalSeconds), stoppingToken);
            }
            catch (OracleException ex)
            {
                backoffSeconds = backoffSeconds == 0 ? 2 : Math.Min(backoffSeconds * 2, 60);
                _logger.LogError(ex, "Oracle error — retrying in {Backoff}s", backoffSeconds);
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), stoppingToken);
            }
            catch (Exception ex)
            {
                backoffSeconds = backoffSeconds == 0 ? 2 : Math.Min(backoffSeconds * 2, 60);
                _logger.LogError(ex, "Unexpected error — retrying in {Backoff}s", backoffSeconds);
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), stoppingToken);
            }
        }

        _logger.LogInformation("OracleCdcReader shutting down gracefully");
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        long? lastScn = _checkpoint.ReadCheckpoint();
        long currentScn = await _logMiner.GetCurrentScnAsync(ct);

        if (lastScn is null)
        {
            _checkpoint.WriteCheckpoint(currentScn);
            _logger.LogInformation("First run — checkpoint initialized at SCN {Scn}", currentScn);
            return;
        }

        if (currentScn <= lastScn.Value)
        {
            return;
        }

        long startScn = lastScn.Value;
        long endScn = currentScn;
        int eventCount = 0;

        await foreach (var evt in _logMiner.ReadChangesAsync(startScn, endScn, ct))
        {
            await _writer.WriteEventAsync(evt);
            eventCount++;

            var shortTable = evt.TableName.Contains('.')
                ? evt.TableName.Split('.')[^1]
                : evt.TableName;

            _logger.LogInformation("[{Time}] {Op} on {Table} | SCN: {Scn}",
                evt.Timestamp.ToString("HH:mm:ss"),
                evt.Operation,
                shortTable,
                evt.Scn);

            if (_syncSettings.Enabled)
            {
                try
                {
                    var parsed = LogMinerSqlParser.Parse(evt.Operation, evt.SqlRedo, evt.SqlUndo);
                    await _creatioSync.SyncChangeAsync(evt.Operation, parsed, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Creatio sync failed for SCN {Scn} — CDC file written, continuing", evt.Scn);
                    await _writer.WriteErrorAsync($"Creatio sync failed SCN {evt.Scn}: {ex.Message}");
                }
            }
        }

        _checkpoint.WriteCheckpoint(endScn);

        if (eventCount > 0)
        {
            _logger.LogInformation("Processed {Count} change event(s) — checkpoint at SCN {Scn}", eventCount, endScn);
        }
    }
}

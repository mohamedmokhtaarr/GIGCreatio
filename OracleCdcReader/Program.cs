using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using OracleCdcReader.Services;

var builder = Host.CreateApplicationBuilder(args);

builder.Configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);

builder.Logging.AddConsole();

builder.Services.AddSingleton<CheckpointService>();
builder.Services.AddSingleton<ChangeWriter>();
builder.Services.AddSingleton<LogMinerService>();
builder.Services.AddHostedService<CdcWorker>();

var host = builder.Build();
await host.RunAsync();

// ---------------------------------------------------------------------------
// BackgroundService that drives the CDC polling loop
// ---------------------------------------------------------------------------
sealed class CdcWorker : BackgroundService
{
    private readonly LogMinerService _logMiner;
    private readonly CheckpointService _checkpoint;
    private readonly ChangeWriter _writer;
    private readonly ILogger<CdcWorker> _logger;
    private readonly int _pollIntervalSeconds;

    public CdcWorker(
        LogMinerService logMiner,
        CheckpointService checkpoint,
        ChangeWriter writer,
        IConfiguration configuration,
        ILogger<CdcWorker> logger)
    {
        _logMiner = logMiner;
        _checkpoint = checkpoint;
        _writer = writer;
        _logger = logger;
        _pollIntervalSeconds = configuration.GetValue("Polling:IntervalSeconds", 3);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OracleCdcReader started — polling every {Interval}s", _pollIntervalSeconds);

        // One-time, best-effort heads-up if unchanged fields won't be fully captured.
        await _logMiner.WarnIfSupplementalLoggingMissingAsync(stoppingToken);

        int backoffSeconds = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken);

                // Reset backoff on success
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
                // Connection drop or other Oracle error — exponential backoff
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
        // Determine SCN range
        long? lastScn = _checkpoint.ReadCheckpoint();
        long currentScn = await _logMiner.GetCurrentScnAsync(ct);

        if (lastScn is null)
        {
            // First run — save current SCN as starting point
            _checkpoint.WriteCheckpoint(currentScn);
            _logger.LogInformation("First run — checkpoint initialized at SCN {Scn}", currentScn);
            return;
        }

        if (currentScn <= lastScn.Value)
        {
            // No new changes
            return;
        }

        long startScn = lastScn.Value;
        long endScn = currentScn;
        int eventCount = 0;

        await foreach (var evt in _logMiner.ReadChangesAsync(startScn, endScn, ct))
        {
            await _writer.WriteEventAsync(evt);
            eventCount++;

            // Console summary line
            var shortTable = evt.TableName.Contains('.')
                ? evt.TableName.Split('.')[^1]
                : evt.TableName;

            _logger.LogInformation("[{Time}] {Op} on {Table} | SCN: {Scn}",
                evt.Timestamp.ToString("HH:mm:ss"),
                evt.Operation,
                shortTable,
                evt.Scn);
        }

        // Update checkpoint to current SCN
        _checkpoint.WriteCheckpoint(endScn);

        if (eventCount > 0)
        {
            _logger.LogInformation("Processed {Count} change event(s) — checkpoint at SCN {Scn}", eventCount, endScn);
        }
    }
}

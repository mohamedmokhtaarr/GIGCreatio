using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OracleCdcReader.Models;

namespace OracleCdcReader.Services;

public sealed class ChangeWriter
{
    private readonly string _outputDirectory;
    private readonly ILogger<ChangeWriter> _logger;

    public ChangeWriter(IConfiguration configuration, ILogger<ChangeWriter> logger)
    {
        _logger = logger;
        _outputDirectory = configuration["Output:Directory"]
            ?? throw new InvalidOperationException("Output:Directory is not configured in appsettings.json");

        Directory.CreateDirectory(_outputDirectory);
    }

    public async Task WriteEventAsync(CdcChangeEvent evt)
    {
        var fileName = $"cdc_changes_{DateTime.Now:yyyyMMdd}.txt";
        var filePath = Path.Combine(_outputDirectory, fileName);

        var parsed = LogMinerSqlParser.Parse(evt.Operation, evt.SqlRedo, evt.SqlUndo);

        var block = $"""
            =====================================
            Timestamp : {evt.Timestamp:yyyy-MM-dd HH:mm:ss}
            Operation : {evt.Operation}
            Table     : {evt.TableName}
            SCN       : {evt.Scn}
            TxnId     : {evt.TransactionId}
            {FormatColumns(parsed)}
            SQL_REDO  : {evt.SqlRedo}
            SQL_UNDO  : {evt.SqlUndo}
            =====================================

            """;

        await File.AppendAllTextAsync(filePath, block);
    }

    // Renders the parsed column-level view: which columns changed and their new/old values.
    private static string FormatColumns(Models.ParsedChange parsed)
    {
        var sb = new System.Text.StringBuilder();

        if (parsed.ChangedColumns.Count > 0)
            sb.AppendLine($"Changed   : {string.Join(", ", parsed.ChangedColumns)}");

        if (parsed.NewValues.Count > 0)
        {
            sb.AppendLine("New values:");
            AppendValues(sb, parsed.NewValues);
        }

        if (parsed.OldValues.Count > 0)
        {
            sb.AppendLine("Old values:");
            AppendValues(sb, parsed.OldValues);
        }

        if (parsed.UnchangedValues.Count > 0)
        {
            sb.AppendLine("Unchanged :");
            AppendValues(sb, parsed.UnchangedValues);
        }

        // Trim the trailing newline so the block's line spacing stays tight.
        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static void AppendValues(System.Text.StringBuilder sb, IReadOnlyDictionary<string, string?> values)
    {
        int width = values.Keys.Max(k => k.Length);
        foreach (var kvp in values)
            sb.AppendLine($"  {kvp.Key.PadRight(width)} = {kvp.Value ?? "<NULL>"}");
    }

    public async Task WriteErrorAsync(string message)
    {
        var fileName = $"errors_{DateTime.Now:yyyyMMdd}.txt";
        var filePath = Path.Combine(_outputDirectory, fileName);

        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
        await File.AppendAllTextAsync(filePath, line);

        _logger.LogError("Error logged to {File}: {Message}", fileName, message);
    }
}

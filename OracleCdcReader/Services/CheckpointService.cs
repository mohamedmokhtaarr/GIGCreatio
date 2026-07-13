using Microsoft.Extensions.Logging;

namespace OracleCdcReader.Services;

public sealed class CheckpointService
{
    private const string FileName = "checkpoint.txt";
    private readonly string _filePath;
    private readonly ILogger<CheckpointService> _logger;

    public CheckpointService(ILogger<CheckpointService> logger)
    {
        _logger = logger;
        _filePath = Path.Combine(AppContext.BaseDirectory, FileName);
    }

    public long? ReadCheckpoint()
    {
        if (!File.Exists(_filePath))
        {
            _logger.LogInformation("No checkpoint file found — will initialize from current SCN");
            return null;
        }

        var text = File.ReadAllText(_filePath).Trim();
        if (long.TryParse(text, out var scn))
        {
            _logger.LogInformation("Resuming from checkpoint SCN {Scn}", scn);
            return scn;
        }

        _logger.LogWarning("Checkpoint file exists but contains invalid data: {Text}", text);
        return null;
    }

    public void WriteCheckpoint(long scn)
    {
        File.WriteAllText(_filePath, scn.ToString());
        _logger.LogDebug("Checkpoint updated to SCN {Scn}", scn);
    }
}

namespace OracleCdcReader.Configuration;

public sealed class CreatioSettings
{
    public const string SectionName = "Creatio";

    public string BaseUrl { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;
}

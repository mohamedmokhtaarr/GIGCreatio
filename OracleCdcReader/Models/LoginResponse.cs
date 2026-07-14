using System.Text.Json.Serialization;

namespace OracleCdcReader.Models;

public sealed class LoginResponse
{
    [JsonPropertyName("Code")]
    public int Code { get; set; }

    [JsonPropertyName("Message")]
    public string? Message { get; set; }
}

using System.Text.Json.Serialization;

namespace OracleCdcReader.Models;

public sealed class LoginRequest
{
    [JsonPropertyName("UserName")]
    public string UserName { get; set; } = string.Empty;

    [JsonPropertyName("UserPassword")]
    public string UserPassword { get; set; } = string.Empty;
}

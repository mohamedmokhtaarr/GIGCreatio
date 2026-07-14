using System.Text.Json;
using System.Text.Json.Serialization;

namespace OracleCdcReader.Infrastructure;

internal static class CreatioJsonSerializerOptions
{
    public static JsonSerializerOptions Default { get; } = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };
}

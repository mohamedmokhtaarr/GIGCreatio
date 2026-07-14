using System.Net.Http.Json;
using System.Text.Json;
using OracleCdcReader.Infrastructure;

namespace OracleCdcReader.Services;

public sealed class CreatioDataServiceClient
{
    private readonly HttpClient _httpClient;
    private readonly CreatioAuthService _authService;
    private readonly Uri _baseUri;

    public CreatioDataServiceClient(HttpClient httpClient, CreatioAuthService authService, string baseUrl)
    {
        _httpClient = httpClient;
        _authService = authService;
        _baseUri = new Uri(baseUrl.TrimEnd('/') + "/");
    }

    public async Task<JsonElement?> SelectByFieldAsync(
        string schemaName,
        string fieldName,
        string fieldValue,
        IReadOnlyCollection<string> columns,
        CancellationToken cancellationToken = default)
    {
        var columnItems = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = ColumnExpression("Id")
        };

        foreach (var column in columns)
        {
            columnItems[column] = ColumnExpression(column);
        }

        var payload = new Dictionary<string, object?>
        {
            ["rootSchemaName"] = schemaName,
            ["operationType"] = 0,
            ["rowCount"] = 1,
            ["columns"] = new Dictionary<string, object?> { ["items"] = columnItems },
            ["filters"] = FieldEqualsFilter(fieldName, fieldValue, dataValueType: 1)
        };

        using var response = await SendAsync("0/DataService/json/reply/SelectQuery", payload, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("success", out var success) ||
            success.ValueKind != JsonValueKind.True)
        {
            throw new HttpRequestException(
                $"Creatio DataService select failed. Body: {document.RootElement.GetRawText()}");
        }

        if (!document.RootElement.TryGetProperty("rows", out var rows) ||
            rows.ValueKind != JsonValueKind.Array ||
            rows.GetArrayLength() == 0)
        {
            return null;
        }

        return rows[0].Clone();
    }

    public async Task InsertAsync(
        string schemaName,
        IReadOnlyDictionary<string, object?> columnValues,
        CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["rootSchemaName"] = schemaName,
            ["operationType"] = 1,
            ["columnValues"] = new Dictionary<string, object?>
            {
                ["items"] = BuildColumnValueItems(columnValues)
            }
        };

        using var response = await SendAsync("0/DataService/json/reply/InsertQuery", payload, cancellationToken);
        await EnsureSuccessResponseAsync(response, cancellationToken);
    }

    public async Task UpdateByIdAsync(
        string schemaName,
        Guid recordId,
        IReadOnlyDictionary<string, object?> columnValues,
        CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["rootSchemaName"] = schemaName,
            ["operationType"] = 1,
            ["columnValues"] = new Dictionary<string, object?>
            {
                ["items"] = BuildColumnValueItems(columnValues)
            },
            ["filters"] = IdEqualsFilter(recordId)
        };

        using var response = await SendAsync("0/DataService/json/reply/UpdateQuery", payload, cancellationToken);
        await EnsureSuccessResponseAsync(response, cancellationToken);
    }

    public async Task DeleteByIdAsync(
        string schemaName,
        Guid recordId,
        CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["rootSchemaName"] = schemaName,
            ["operationType"] = 2,
            ["filters"] = IdEqualsFilter(recordId)
        };

        using var response = await SendAsync("0/DataService/json/reply/DeleteQuery", payload, cancellationToken);
        await EnsureSuccessResponseAsync(response, cancellationToken);
    }

    private async Task EnsureSuccessResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (document.RootElement.TryGetProperty("success", out var success) &&
            success.ValueKind == JsonValueKind.True)
        {
            return;
        }

        throw new HttpRequestException(
            $"Creatio DataService operation failed. Body: {document.RootElement.GetRawText()}");
    }

    private async Task<HttpResponseMessage> SendAsync(
        string relativeUrl,
        object payload,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, relativeUrl))
        {
            Content = JsonContent.Create(payload, options: CreatioJsonSerializerOptions.Default)
        };

        var csrfToken = _authService.GetCsrfToken();
        if (!string.IsNullOrWhiteSpace(csrfToken))
        {
            request.Headers.TryAddWithoutValidation("BPMCSRF", csrfToken);
        }

        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"Creatio DataService request failed with {(int)response.StatusCode} {response.ReasonPhrase}. Body: {body}");
        }

        return response;
    }

    private static Dictionary<string, object?> BuildColumnValueItems(IReadOnlyDictionary<string, object?> columnValues)
    {
        var items = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (column, value) in columnValues)
        {
            items[column] = new Dictionary<string, object?>
            {
                ["expressionType"] = 2,
                ["parameter"] = new Dictionary<string, object?>
                {
                    ["dataValueType"] = value is Guid ? 0 : 1,
                    ["value"] = value switch
                    {
                        null => null,
                        Guid guid => guid.ToString(),
                        _ => value
                    }
                }
            };
        }

        return items;
    }

    private static Dictionary<string, object?> FieldEqualsFilter(
        string fieldName,
        string fieldValue,
        int dataValueType) => new()
    {
        ["items"] = new Dictionary<string, object?>
        {
            ["PrimaryFilter"] = new Dictionary<string, object?>
            {
                ["filterType"] = 1,
                ["comparisonType"] = 3,
                ["isEnabled"] = true,
                ["leftExpression"] = new Dictionary<string, object?>
                {
                    ["expressionType"] = 0,
                    ["columnPath"] = fieldName
                },
                ["rightExpression"] = new Dictionary<string, object?>
                {
                    ["expressionType"] = 2,
                    ["parameter"] = new Dictionary<string, object?>
                    {
                        ["dataValueType"] = dataValueType,
                        ["value"] = fieldValue
                    }
                }
            }
        },
        ["logicalOperation"] = 0,
        ["isEnabled"] = true,
        ["filterType"] = 6
    };

    private static Dictionary<string, object?> IdEqualsFilter(Guid recordId) => new()
    {
        ["items"] = new Dictionary<string, object?>
        {
            ["PrimaryFilter"] = new Dictionary<string, object?>
            {
                ["filterType"] = 1,
                ["comparisonType"] = 3,
                ["isEnabled"] = true,
                ["leftExpression"] = new Dictionary<string, object?>
                {
                    ["expressionType"] = 0,
                    ["columnPath"] = "Id"
                },
                ["rightExpression"] = new Dictionary<string, object?>
                {
                    ["expressionType"] = 2,
                    ["parameter"] = new Dictionary<string, object?>
                    {
                        ["dataValueType"] = 0,
                        ["value"] = recordId.ToString()
                    }
                }
            }
        },
        ["logicalOperation"] = 0,
        ["isEnabled"] = true,
        ["filterType"] = 6
    };

    private static Dictionary<string, object?> ColumnExpression(string columnPath) => new()
    {
        ["expression"] = new Dictionary<string, object?>
        {
            ["expressionType"] = 0,
            ["columnPath"] = columnPath
        }
    };
}

using System.Net;
using System.Net.Http.Json;
using OracleCdcReader.Configuration;
using OracleCdcReader.Infrastructure;
using OracleCdcReader.Models;

namespace OracleCdcReader.Services;

public sealed class CreatioAuthService
{
    private readonly HttpClient _httpClient;
    private readonly CookieContainer _cookieContainer;
    private readonly CreatioSettings _settings;
    private readonly Uri _baseUri;

    public CreatioAuthService(HttpClient httpClient, CookieContainer cookieContainer, CreatioSettings settings)
    {
        _httpClient = httpClient;
        _cookieContainer = cookieContainer;
        _settings = settings;
        _baseUri = new Uri(settings.BaseUrl.TrimEnd('/') + "/");
    }

    public async Task LoginAsync(CancellationToken cancellationToken = default)
    {
        var payload = new LoginRequest
        {
            UserName = _settings.Username,
            UserPassword = _settings.Password
        };

        using var response = await _httpClient.PostAsJsonAsync(
            new Uri(_baseUri, "ServiceModel/AuthService.svc/Login"),
            payload,
            CreatioJsonSerializerOptions.Default,
            cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);

        var loginResult = await response.Content.ReadFromJsonAsync<LoginResponse>(
            CreatioJsonSerializerOptions.Default,
            cancellationToken);

        if (loginResult is null || loginResult.Code != 0)
        {
            throw new InvalidOperationException($"Creatio login failed: {loginResult?.Message ?? "Unknown error"}");
        }
    }

    public string? GetCsrfToken()
    {
        return _cookieContainer
            .GetCookies(_baseUri)
            .Cast<Cookie>()
            .FirstOrDefault(cookie => cookie.Name == "BPMCSRF")
            ?.Value;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new HttpRequestException(
            $"Creatio request failed with {(int)response.StatusCode} {response.ReasonPhrase}. Body: {body}");
    }
}

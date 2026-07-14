using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OracleCdcReader.Configuration;
using OracleCdcReader.Services;

namespace OracleCdcReader.Composition;

public sealed class CreatioServiceFactory
{
    public static CreatioMembersSyncService CreateSyncService(
        IConfiguration configuration,
        IServiceProvider services)
    {
        var creatioSettings = configuration.GetSection(CreatioSettings.SectionName).Get<CreatioSettings>()
            ?? throw new InvalidOperationException("Creatio settings are missing from configuration.");

        var syncSettings = configuration.GetSection(SyncSettings.SectionName).Get<SyncSettings>()
            ?? new SyncSettings();

        Validate(creatioSettings);

        var cookieContainer = new CookieContainer();
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = cookieContainer
        };

        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(creatioSettings.BaseUrl.TrimEnd('/') + "/")
        };

        var auth = new CreatioAuthService(httpClient, cookieContainer, creatioSettings);
        var dataService = new CreatioDataServiceClient(httpClient, auth, creatioSettings.BaseUrl);

        return new CreatioMembersSyncService(
            dataService,
            auth,
            syncSettings,
            services.GetRequiredService<ILogger<CreatioMembersSyncService>>());
    }

    private static void Validate(CreatioSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            throw new InvalidOperationException("Creatio:BaseUrl is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.Username))
        {
            throw new InvalidOperationException("Creatio:Username is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.Password))
        {
            throw new InvalidOperationException("Creatio:Password is required.");
        }
    }
}

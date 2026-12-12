using Lilia.Api.Features.TypstApp.Services;

namespace Lilia.Api.Features.TypstApp;

/// <summary>
/// Lilia for Typst PoC 1's services (12 Dec 2026). Registered whatever <c>Features:TypstApp</c> says: constructing them
/// starts nothing; a <c>typst watch</c> starts only when someone joins a document on <c>/hubs/typst</c>, which is
/// mapped only with the setting on.
/// </summary>
public static class TypstAppRegistration
{
    public static IServiceCollection AddTypstApp(this IServiceCollection services)
    {
        services.AddScoped<TypstDocumentStore>();
        services.AddSingleton<TypstSandbox>();
        services.AddSingleton<TypstLiveWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<TypstLiveWorker>());
        return services;
    }
}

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
        services.AddSingleton(sp => sp.GetRequiredService<TypstSandbox>().Limits);
        // A block of up to TypstDocumentStore.MaxSourceBytes comes in one message (13 Dec 2026, the audit's B5: SignalR's
        // default is 32 KB). Here rather than in Program.cs: AddSignalR adds its services once, whoever calls it first.
        services.AddSignalR().AddHubOptions<Hubs.TypstHub>(o => o.MaximumReceiveMessageSize = Hubs.TypstHub.MaximumReceiveMessageSize);
        services.AddSingleton<TypstLiveWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<TypstLiveWorker>());
        return services;
    }
}

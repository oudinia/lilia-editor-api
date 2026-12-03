using Lilia.Api.Features.EpubImport.Services;

namespace Lilia.Api.Features.EpubImport;

/// <summary>
/// The EPUB import onto the catalog (piece 3, 3 Dec 2026). Registered whatever the setting: a registration constructs
/// nothing, and the catalog is loaded on the first import that uses it. <c>Features:EpubImportV2</c> (off by default)
/// decides, per upload, which importer <c>EpubReviewImporter</c> runs: off, the old Clean Up parser, unchanged.
/// </summary>
public static class EpubImportV2Registration
{
    public const string Setting = "Features:EpubImportV2";

    public static IServiceCollection AddEpubImportV2(this IServiceCollection services)
    {
        services.AddScoped<EpubV2Importer>();
        return services;
    }

    public static bool IsOn(IConfiguration config) => config.GetValue<bool>(Setting);
}

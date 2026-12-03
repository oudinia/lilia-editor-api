using Lilia.Api.Features.EpubExport.Services;

namespace Lilia.Api.Features.EpubExport;

/// <summary>
/// The EPUB v2 export's services (piece 1, 3 Dec 2026). Registered whatever the setting: a registration constructs
/// nothing. The catalog, the KaTeX process and the fragment cache are made on the first export, so with
/// <c>Features:EpubExportV2</c> off (the default) nothing of this runs.
/// </summary>
public static class EpubExportV2Registration
{
    public static IServiceCollection AddEpubExportV2(this IServiceCollection services)
    {
        services.AddSingleton<EpubV2CatalogProvider>();
        services.AddSingleton<IEpubV2MathConverter, EpubV2KatexMath>();
        services.AddSingleton<IEpubV2FragmentCache, EpubV2MemoryFragmentCache>();
        services.AddScoped<EpubV2Exporter>();
        return services;
    }
}

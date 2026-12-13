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
        // 13 Dec 2026: spoken descriptions of formulas (Speech Rule Engine in Node, started on the first formula), for the
        // EPUB's alttext and, through TaggedMathSpeech, the accessible PDF's /Alt. Registered here beside the KaTeX
        // converter both use.
        services.AddSingleton<Lilia.Api.Services.IMathSpeech, Lilia.Api.Services.SreMathSpeech>();
        services.AddSingleton<Lilia.Api.Services.TaggedMathSpeech>();
        // Piece 6 (3 Dec 2026): memory in front of the per-user Redis store (UserCache.Store, set at start-up when
        // Redis:ConnectionString is; memory only without it). A factory: made on the first export, never at start-up.
        services.AddSingleton<IEpubV2FragmentCache>(sp => new EpubV2LayeredFragmentCache(
            new EpubV2MemoryFragmentCache(), Lilia.Api.Services.UserCache.Store, () => Lilia.Api.Services.CacheOwner.Current,
            sp.GetRequiredService<ILogger<EpubV2LayeredFragmentCache>>()));
        services.AddScoped<EpubV2Exporter>();
        // Piece 2 (3 Dec 2026): pictures from Lilia's own LaTeX routes, and the EPUBCheck/Ace gate. Constructing either
        // starts nothing: a compile or a checker runs only inside an export.
        // 4 Dec 2026: drawn pictures kept across exports, in memory then the person's Redis store (memory only without it).
        services.AddSingleton(sp => new EpubV2PictureCache(Lilia.Api.Services.UserCache.Store, () => Lilia.Api.Services.CacheOwner.Current,
            sp.GetRequiredService<ILogger<EpubV2PictureCache>>()));
        services.AddScoped<IEpubV2PictureRenderer, EpubV2LatexPictures>();
        // 12 Dec 2026: the checkers run capped (memory, CPU, time), one book at a time, shared with the upload validator.
        services.AddSingleton<EpubCheckRunner>();
        services.AddSingleton<EpubV2Gate>();
        // The upload validator (12 Dec 2026): its route exists only with Features:EpubValidate on (off by default).
        services.AddSingleton<Lilia.Api.Features.EpubValidate.EpubUploadValidator>();
        // 3 Dec 2026: exports that outlive their request (202 + Retry-After while a long book is made and checked).
        services.AddSingleton<EpubV2ExportJobs>();
        return services;
    }
}

using Lilia.Api.Features.Platform.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Features.Platform.Controllers;

/// <summary>
/// <c>GET /api/features</c>: which settings-gated features the web may show (3 Dec 2026, EPUB v2 export piece 6). The
/// web had no way to know a <see cref="FeatureGateAttribute"/> route exists without calling it; the Export dialog's
/// "EPUB (e-book)" option is shown only when <c>epubExportV2</c> is true here.
///
/// <para>Read-only booleans, the same settings the gates read (<see cref="FeatureGateAttribute.IsOn"/>), so the answer
/// and the route can't disagree. Anonymous: it says nothing about anyone, and the web may ask before sign-in has
/// finished. A setting changes only with a restart, so the answer may be kept a minute.</para>
/// </summary>
[ApiController]
[Route("api/features")]
[AllowAnonymous]
public sealed class ServerFeaturesController : ControllerBase
{
    private readonly IConfiguration _config;

    public ServerFeaturesController(IConfiguration config) => _config = config;

    /// <param name="TypstApp">Lilia for Typst, PoC 1 (12 Dec 2026): <c>Features:TypstApp</c>, the <c>/typst</c> app's routes and hub.</param>
    public sealed record ServerFeaturesDto(bool EpubExportV2, bool TypstApp = false);

    [HttpGet]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Client)]
    [ProducesResponseType(typeof(ServerFeaturesDto), StatusCodes.Status200OK)]
    public ActionResult<ServerFeaturesDto> Get() =>
        new ServerFeaturesDto(
            EpubExportV2: FeatureGateAttribute.IsOn(_config, "Features:EpubExportV2"),
            TypstApp: FeatureGateAttribute.IsOn(_config, Lilia.Api.Features.TypstApp.Contracts.TypstAppSetting.Name));
}

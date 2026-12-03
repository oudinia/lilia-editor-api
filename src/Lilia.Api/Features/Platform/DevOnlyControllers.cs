using System.Reflection;
using Microsoft.AspNetCore.Mvc.Controllers;
using Lilia.Api.Features.Platform.Controllers;
using Lilia.Api.Services;

namespace Lilia.Api.Features.Platform;

/// <summary>
/// Leaves the test and developer controllers out of a Production API altogether.
///
/// <para><see cref="E2EController"/> has five anonymous write routes (runs, results,
/// finalize, coverage-events, block-types) whose own header promised an IP allowlist
/// that was never written, and <see cref="DevToolsController"/> mints Stytch
/// magic links, checking "development" inside the handler. Neither belongs on a
/// public API. Not registered means the routes answer 404, nothing to misconfigure.</para>
///
/// <para>A staging API that runs in the Production environment but is the target of CI
/// e2e opts back in with <c>Features:ExposeE2E=true</c> (<c>Features__ExposeE2E</c>).</para>
///
/// <para>3 Dec 2026: a controller marked <see cref="FeatureGateAttribute"/> is left out the same way while its setting
/// is off (the EPUB v2 export, <c>Features:EpubExportV2</c>). The setting is read when the routes are built, after
/// start-up, so a test host's settings count; no controller today but the gated ones is affected.</para>
/// </summary>
public sealed class DevOnlyControllerFeatureProvider : ControllerFeatureProvider
{
    private static readonly HashSet<Type> DevOnly = new() { typeof(E2EController), typeof(DevToolsController) };
    private readonly bool _hide;
    private readonly IConfiguration _config;

    public DevOnlyControllerFeatureProvider(IWebHostEnvironment env, IConfiguration config)
    {
        _hide = env.IsProduction() && !config.GetValue<bool>("Features:ExposeE2E");
        _config = config;
    }

    protected override bool IsController(TypeInfo typeInfo) =>
        base.IsController(typeInfo) && !(_hide && DevOnly.Contains(typeInfo.AsType())) && !GatedOff(typeInfo);

    private bool GatedOff(TypeInfo typeInfo) =>
        typeInfo.GetCustomAttribute<Lilia.Api.Features.Platform.Contracts.FeatureGateAttribute>() is { } gate
        && !Lilia.Api.Features.Platform.Contracts.FeatureGateAttribute.IsOn(_config, gate.Setting);
}

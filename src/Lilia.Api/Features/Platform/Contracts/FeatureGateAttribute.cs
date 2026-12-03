using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lilia.Api.Features.Platform.Contracts;

/// <summary>
/// A controller that exists only while a setting is on (3 Dec 2026, the EPUB v2 export: "Off: the route answers 404
/// as if it didn't exist"). <c>DevOnlyControllerFeatureProvider</c> leaves a gated controller out of the
/// application while its setting is false or missing, so its routes answer 404 before sign-in or anything else runs;
/// this filter is the second lock, answering 404 should the controller be reached anyway.
///
/// <para>The setting is read when the API builds its routes (once, after start-up): switching it needs a restart,
/// which is how every Lilia setting is changed.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class FeatureGateAttribute : Attribute, IResourceFilter
{
    /// <summary>The boolean setting, e.g. <c>Features:EpubExportV2</c> (<c>Features__EpubExportV2</c> in the environment).</summary>
    public string Setting { get; }

    public FeatureGateAttribute(string setting) => Setting = setting;

    public static bool IsOn(IConfiguration config, string setting) => config.GetValue<bool>(setting);

    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var config = context.HttpContext.RequestServices.GetService<IConfiguration>();
        if (config is null || !IsOn(config, Setting)) context.Result = new NotFoundResult();
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}

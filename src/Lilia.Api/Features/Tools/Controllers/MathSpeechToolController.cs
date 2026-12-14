using System.Text.Json;
using System.Threading.RateLimiting;
using Lilia.Api.Features.Tools.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lilia.Api.Features.Tools.Controllers;

/// <summary>The body of <c>POST /api/tools/math-speech</c>.</summary>
public sealed record MathSpeechToolRequest(string? Latex);

/// <summary>
/// <c>POST /api/tools/math-speech</c> <c>{ "latex": "…" }</c> → <c>{ "speech": "…", "mathml": "&lt;math …&gt;" }</c>:
/// the public "Hear your formula" tool on liliaeditor.com/tools/hear-your-formula (13 Dec 2026). No sign-in. The
/// <c>latex</c> field may hold MathML too (14 Dec 2026): a <c>&lt;math&gt;</c> element is read as MathML. Errors are
/// <c>{ "message", "code" }</c>: 400 for the formula (<c>empty</c>, <c>too-long</c>, <c>not-allowed</c>,
/// <c>invalid-latex</c>, <c>invalid-mathml</c>, <c>unspeakable</c>), 503 for the server (<c>disabled</c>, <c>busy</c>, <c>unavailable</c>),
/// 429 past the limit per address (<see cref="RateLimitPolicy"/>). The site calls it from the browser, under the API's
/// usual CORS list (liliaeditor.com is on it).
///
/// <para><b>The body may come as <c>text/plain</c></b> as well as <c>application/json</c>, and is read here rather than
/// by MVC's JSON formatter. The site sends text/plain so the browser makes a "simple" request, with no CORS preflight:
/// editor.liliaeditor.com/api passes through the editor's <c>vite preview</c>, whose own CORS check answers every
/// preflight itself and allows only localhost (checked 13 Dec 2026: a preflight from https://liliaeditor.com got 204 with
/// no Access-Control-Allow-Origin, while the request itself reaches the API, which allows that origin).</para>
/// </summary>
[ApiController]
[Route("api/tools/math-speech")]
[AllowAnonymous]
public sealed class MathSpeechToolController(MathSpeechTool tool) : ControllerBase
{
    public const string RateLimitPolicy = "tool-math-speech";

    // Room for 20,000 characters of MathML (MathSpeechTool.MaxMathMLChars), escaped as JSON, some of them not ASCII.
    private const int MaxBodyBytes = 128 * 1024;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [HttpPost]
    [EnableRateLimiting(RateLimitPolicy)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Hear(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        MathSpeechToolRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<MathSpeechToolRequest>(Request.Body, Web, ct);
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
        {
            return BadRequest(new { message = "Send the formula as JSON: { \"latex\": \"\\frac{a}{b}\" }.", code = "bad-request" });
        }
        var answer = await tool.HearAsync(request?.Latex, ct);
        if (answer.Ok) return Ok(new { speech = answer.Speech, mathml = answer.MathML });
        if (answer.Status == StatusCodes.Status503ServiceUnavailable) Response.Headers.RetryAfter = "10";
        return StatusCode(answer.Status, new { message = answer.Message, code = answer.Code });
    }

    /// <summary>
    /// The tool's limit per address: <c>RateLimit:MathSpeechToolPerMinute</c> (30) and <c>RateLimit:MathSpeechToolPerDay</c>
    /// (300), both counted. Behind the Cloudflare tunnel the connection is local, so Cloudflare's header names the visitor
    /// (as the support form reads it); anywhere else the connection itself does. On in tests too, unlike the global limit:
    /// the tests set their own numbers.
    /// </summary>
    public static void AddRateLimit(RateLimiterOptions options) =>
        options.AddPolicy(RateLimitPolicy, http =>
        {
            var config = http.RequestServices.GetRequiredService<IConfiguration>();
            var perMinute = Math.Max(1, config.GetValue("RateLimit:MathSpeechToolPerMinute", 30));
            var perDay = Math.Max(1, config.GetValue("RateLimit:MathSpeechToolPerDay", 300));
            return RateLimitPartition.Get(ClientAddress(http), _ => RateLimiter.CreateChained(
                new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }),
                new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions { PermitLimit = perDay, Window = TimeSpan.FromDays(1) })));
        });

    internal static string ClientAddress(HttpContext http)
    {
        var remote = http.Connection.RemoteIpAddress;
        var cf = http.Request.Headers["CF-Connecting-IP"].FirstOrDefault();
        if ((remote is null || System.Net.IPAddress.IsLoopback(remote)) && !string.IsNullOrWhiteSpace(cf)) return cf.Trim();
        return remote?.ToString() ?? "unknown";
    }
}

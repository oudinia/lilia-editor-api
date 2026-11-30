using System.Security.Claims;

namespace Lilia.Api.Mcp;

/// <summary>
/// Sign-in for outside apps (MCP step 2; the user, 12 Oct: "go ahead with step 2"). Claude, ChatGPT
/// or another MCP client signs the author in through Stytch Connected Apps:
///
/// <list type="number">
/// <item>The client calls <c>/api/mcp</c> without a token and gets a 401 whose
///   <c>WWW-Authenticate</c> names this server's resource metadata (RFC 9728).</item>
/// <item>The metadata names the authorization server: our Stytch project's domain. The client
///   registers itself there (dynamic client registration) and opens Stytch's authorize URL, which is
///   the editor's consent page, <c>/oauth/authorize</c> (Stytch's <c>IdentityProvider</c>).</item>
/// <item>The author signs in to Lilia if needed and approves; Stytch gives the client an access token:
///   a JWT signed with the same keys as Lilia's session tokens, with a <c>client_id</c> claim.</item>
/// </list>
///
/// <para>Such a token is accepted at <c>/api/mcp</c> only. It is the author's consent to the MCP tools,
/// not to the whole API: the rest of <c>/api</c> refuses it (<see cref="RejectOutsideMcp"/>).</para>
/// </summary>
public static class McpOAuth
{
    public const string Endpoint = "/api/mcp";

    /// <summary>RFC 9728's well-known path for the resource <c>…/api/mcp</c>.</summary>
    public const string MetadataPath = "/.well-known/oauth-protected-resource/api/mcp";

    /// <summary>
    /// The address apps use to reach this server. Apps check that the metadata's resource is the
    /// URL they connected to, so it is set on its own: production's Email:BaseUrl is the machine's
    /// address (12 Oct), and the test copy sets https://test.liliaeditor.com.
    /// </summary>
    public static string PublicOrigin(IConfiguration config) =>
        (config["Mcp:PublicOrigin"] ?? config["Email:BaseUrl"] ?? "https://editor.liliaeditor.com").TrimEnd('/');

    /// <summary>The Stytch project domain that issues the tokens (no trailing slash).</summary>
    /// <summary>
    /// The token issuers the API accepts: Stytch's session issuer (stytch.com/&lt;project&gt;), the authorization server
    /// (Connected Apps tokens, the MCP sign-in), and Stytch:AdditionalIssuers, comma-separated (an address the project
    /// issued under before, kept while its tokens are alive).
    /// </summary>
    public static string[] ValidIssuers(string? sessionIssuer, IConfiguration config) =>
        new[] { sessionIssuer, AuthorizationServer(config) }
            .Concat((config["Stytch:AdditionalIssuers"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(i => i.TrimEnd('/')))
            .Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).Distinct(StringComparer.Ordinal).ToArray();

    public static string? AuthorizationServer(IConfiguration config) =>
        config["Mcp:AuthorizationServer"]?.TrimEnd('/') is { Length: > 0 } s ? s : null;

    public static object Metadata(IConfiguration config) => new Dictionary<string, object?>
    {
        ["resource"] = PublicOrigin(config) + Endpoint,
        ["authorization_servers"] = AuthorizationServer(config) is { } a ? new[] { a } : Array.Empty<string>(),
        // documents:read / documents:write are Stytch RBAC custom scopes, advertised only once
        // edits need the scope (Mcp:RequireWriteScope): a scope Stytch doesn't know would break sign-in.
        ["scopes_supported"] = LiliaMcpWriteTools.RequireWriteScope(config)
            ? new[] { "openid", "email", "profile", "offline_access", "documents:read", LiliaMcpWriteTools.WriteScope }
            : new[] { "openid", "email", "profile", "offline_access" },
        ["bearer_methods_supported"] = new[] { "header" },
        ["resource_name"] = "Lilia",
        ["resource_documentation"] = PublicOrigin(config) + "/help",
    };

    /// <summary>The 401 at /api/mcp says where the metadata is, whichever scheme refused the request.</summary>
    public static IApplicationBuilder UseMcpChallenge(this IApplicationBuilder app)
    {
        var config = app.ApplicationServices.GetRequiredService<IConfiguration>();
        var header = $"Bearer resource_metadata=\"{PublicOrigin(config)}{MetadataPath}\"";
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(Endpoint))
            {
                context.Response.OnStarting(() =>
                {
                    if (context.Response.StatusCode == StatusCodes.Status401Unauthorized)
                        context.Response.Headers.WWWAuthenticate = header;
                    return Task.CompletedTask;
                });
            }
            await next();
        });
    }

    public static IEndpointRouteBuilder MapMcpMetadata(this IEndpointRouteBuilder app)
    {
        var config = app.ServiceProvider.GetRequiredService<IConfiguration>();
        app.MapGet(MetadataPath, () => Results.Json(Metadata(config))).AllowAnonymous();
        // Clients that read the resource's own path first (older drafts).
        app.MapGet("/.well-known/oauth-protected-resource", () => Results.Json(Metadata(config))).AllowAnonymous();
        app.MapOpenAiAppsChallenge();
        return app;
    }

    /// <summary>The address OpenAI fetches to check the domain is ours (ChatGPT app directory, 30 Nov 2026).</summary>
    public const string OpenAiAppsChallengePath = "/.well-known/openai-apps-challenge";

    /// <summary>The setting holding OpenAI's verification token (env <c>OpenAI__AppsChallengeToken</c>).</summary>
    public const string OpenAiAppsChallengeKey = "OpenAI:AppsChallengeToken";

    /// <summary>
    /// OpenAI's domain check for the ChatGPT app directory: a GET answers the configured token as plain text, exactly
    /// (trimmed, no newline added). No sign-in, since OpenAI's fetcher has none; outside the request limit, since
    /// a refused fetch would fail the verification and the answer costs nothing; a plain 404 while no token is set.
    /// The token is read on each request and never logged.
    /// </summary>
    public static IEndpointRouteBuilder MapOpenAiAppsChallenge(this IEndpointRouteBuilder app)
    {
        app.MapGet(OpenAiAppsChallengePath, (IConfiguration config) =>
            config[OpenAiAppsChallengeKey]?.Trim() is { Length: > 0 } token
                ? Results.Text(token, "text/plain")
                : Results.NotFound())
            .AllowAnonymous().DisableRateLimiting();
        return app;
    }

    /// <summary>A Stytch Connected Apps access token: it names the app it was issued to.</summary>
    public static bool IsConnectedAppToken(ClaimsPrincipal? user) => user?.FindFirst("client_id") is not null;

    /// <summary>
    /// An app's token reaches the MCP tools and nothing else: without this, an app the author
    /// allowed to read documents through Claude could call any endpoint, deletes included.
    /// Runs after authentication, whatever scheme signed the request in.
    /// </summary>
    public static IApplicationBuilder UseConnectedAppBoundary(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (!AllowedHere(context.User, context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "connected_app_token",
                    message = "This token was issued to a connected app; it is only accepted at /api/mcp.",
                });
                return;
            }
            await next();
        });

    public static bool AllowedHere(ClaimsPrincipal? user, PathString path) =>
        !IsConnectedAppToken(user) || path.StartsWithSegments(Endpoint);
}

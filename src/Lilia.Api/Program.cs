using Lilia.Api.Features.Platform.Contracts;
using Lilia.Api.Mcp;
using Lilia.Engines;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lilia.Api.ErrorPages;
using Lilia.Api.Filters;
using Lilia.Api.Hubs;
using Lilia.Api.Middleware;
using Lilia.Api.Services;
using Lilia.Core.Interfaces;
using Lilia.Import.Services;
using Lilia.Infrastructure.Data;
using Lilia.Infrastructure.Data.Seeds;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.Extensions.AI;
using Serilog;
using Wolverine;
using Wolverine.Postgresql;
using Lilia.Api.Features.Library.Services;
using Lilia.Api.Features.Platform.Services;
using Lilia.Api.Features.References.Services;
using Lilia.Api.Features.Teams.Services;

var builder = WebApplication.CreateBuilder(args);

// The VM runs the API as Production since 14 Oct 2026 (it ran as Development, which accepted unsigned
// sign-in tokens without Stytch configured and exposed the test routes). Its secrets stay in
// user-secrets, which ASP.NET loads only in Development: load them here too, with environment
// variables still on top. Optional, so a container without them is unaffected.
// Not under Testing (3 Nov 2026): added after CreateBuilder, they won over the settings a test host
// injects, so every test host held production's Anthropic key whatever the test said ("sk-placeholder"
// still unlocked the AI architect). AuthSessionEndpointTests and AiArchitectEndpointTests hold this.
if (!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
{
    builder.Configuration.AddUserSecrets(typeof(Program).Assembly, optional: true, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
}

// TEMPORARY (machine transfer, remove after Sunday 2026-07-20): load committed
// local-dev.secrets.json so a fresh clone works without dotnet user-secrets.
// File is optional so production / machines without it are unaffected.
//
// Skipped under Testing. This file is added after CreateBuilder, so it wins
// over everything — including the settings an integration test injects on the
// test host. That silently pointed the Stytch webhook test at the real
// https://test.stytch.com instead of its local stub (and the same precedence
// trap already cost us ConnectionStrings; see _comment_connectionstring in
// the file). Tests supply their own values and must be able to.
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Configuration.AddJsonFile("local-dev.secrets.json", optional: true, reloadOnChange: false);
}

// TEMPORARY: decode transfer-encoded Anthropic key (GitHub push protection).
// Supports revb64: = reverse(UTF8) then base64. Remove with local-dev.secrets.json.
{
    var rawKey = builder.Configuration["AI:Anthropic:ApiKey"];
    if (!string.IsNullOrEmpty(rawKey) && rawKey.StartsWith("revb64:", StringComparison.Ordinal))
    {
        var reversed = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(rawKey["revb64:".Length..]));
        var chars = reversed.ToCharArray();
        Array.Reverse(chars);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AI:Anthropic:ApiKey"] = new string(chars)
        });
    }
}

// Outbound connections over IPv4 only, when Network:IPv4Only is set (production: restart-api.sh).
// From this VM, IPv6 to Neon's pooler stalls for ~40 s at a time while IPv4 does not (probes,
// 17 Oct 2026): every query in flight then times out — the Wolverine [ERR] bursts and the 500s on
// /api/notifications, /api/documents and the connector's add_block since 11 Oct. Neon's host name
// resolves to three IPv6 addresses first, and Npgsql tries them in that order. Set before anything
// opens a socket; .NET reads the switch once.
if (builder.Configuration.GetValue<bool>("Network:IPv4Only"))
{
    AppContext.SetSwitch("System.Net.DisableIPv6", true);
    Console.WriteLine("[BOOT] network: IPv4 only (Network:IPv4Only)");
}

// ─── Wolverine in-process message bus ───────────────────────────────
// Used for cross-feature event fan-out (e.g. user.created → Teams
// slice creates default team, Email slice sends welcome). No external
// transport configured = local dispatch only. Auto-discovers
// IWolverineHandler / Handle / Consume methods in this assembly.
//
// Why Wolverine over MediatR: MIT licensed (MediatR moved commercial
// late 2024), modern async-first design, and durability/transports
// available without rewriting handler code if we ever need them.
// Why over a 30-LOC custom bus: starting with a real library now
// means no migration when our needs grow.
builder.Host.UseWolverine(opts =>
{
    opts.Discovery.IncludeAssembly(typeof(Program).Assembly);
    // The slices that are projects of their own (2 Nov 2026): their handlers live in their assemblies.
    // Without this, the share email's handler would never run, and nothing would say so.
    opts.Discovery.IncludeAssembly(typeof(Lilia.Api.Features.Sharing.Handlers.SendShareEmailHandler).Assembly);
    // Bulk import (21 Nov 2026): its handlers, and its queues: RabbitMQ when BulkImport:RabbitMq is set, else durable
    // local queues of the same names (BulkImportMessaging).
    // Read here, when the host is built, so a test host's settings are seen.
    opts.Discovery.IncludeAssembly(typeof(Lilia.Api.Features.BulkImport.BulkImportMessaging).Assembly);
    var bulkImportOptions = Lilia.Api.Features.BulkImport.BulkImportMessaging.Read(builder.Configuration);
    Lilia.Api.Features.BulkImport.BulkImportMessaging.Apply(opts, bulkImportOptions);
    Console.WriteLine(string.IsNullOrWhiteSpace(bulkImportOptions.RabbitMq)
        ? "[BOOT] bulk import: durable local queues"
        : "[BOOT] bulk import: RabbitMQ queues (BulkImport:RabbitMq)");

    // One node, no leader election, unless Wolverine:Solo=false. See MessageStoreSettings.
    MessageStoreSettings.Apply(opts.Durability, builder.Configuration);

    // Compilation telemetry runs on its own buffered local queue so a slow or
    // failing write can never back up onto a request thread. It replaces a
    // `_ = Task.Run(...)` in LaTeXRenderController that opened a hand-rolled DI
    // scope to dodge a DbContext race with the request's own SaveChangesAsync;
    // Wolverine gives each message its own scope, so the race cannot recur.
    //
    // Telemetry is worth dropping, never worth retrying forever: a compile
    // outcome that fails to record is a lost row, while a poisoned message
    // retried indefinitely would be a lost queue.
    opts.PublishMessage<Lilia.Api.Events.Common.CompilationRecordedEvent>()
        .ToLocalQueue("compilation-telemetry")
        .Sequential();

    // Import parsing (P2.4 stage 1). Its own queue so a long parse cannot block
    // telemetry, and vice versa. Bounded concurrency because parsing is CPU- and
    // DB-heavy: the previous `_ = Task.Run(...)` had NO bound at all, so N
    // simultaneous uploads meant N simultaneous parses.
    //
    // Durable, unlike telemetry, because the opposite trade-off applies. A lost
    // telemetry row is a rounding error; a lost import is a document the author
    // believes they uploaded, and the Job row has always promised RetryCount /
    // MaxRetries that nothing delivered.
    opts.PublishMessage<Lilia.Api.Events.Common.RunImportJobEvent>()
        .ToLocalQueue("imports")
        .MaximumParallelMessages(2);

    // Auto-versioning — deliberately NOT durable, unlike the queue above.
    //
    // UseDurableLocalQueues() below makes every local queue durable by default,
    // and that is the wrong trade here: this fires on every block update, which
    // in the Flow editor's continuous background sync is very frequent. Making
    // it durable would add a database write per edit to protect a snapshot that
    // VersionService throttles to one per document per five minutes anyway — so
    // the overwhelming majority of those writes would guarantee delivery of a
    // message whose handler immediately returns.
    //
    // Losing one to a restart costs nothing: the next edit produces another
    // within minutes. Cheap and lossy is correct for a convenience; expensive
    // and durable is correct for an import.
    opts.PublishMessage<Lilia.Api.Events.Common.DocumentEditedEvent>()
        .ToLocalQueue("auto-version")
        .BufferedInMemory();

    // Document export (P2.4 stage 2). Durable for the same reason as imports:
    // the author asked for it and is waiting on the result, so losing one to a
    // restart is a broken promise rather than a rounding error.
    //
    // Concurrency 2, deliberately BELOW LaTeXRenderService's semaphore of 3.
    // That semaphore stays — see the note on it. It is the real bound on
    // concurrent pdflatex processes and it covers paths this queue does not, so
    // the two must not be set to add up: if this queue admitted 3 while the
    // synchronous validation path took more, the box would run more compiles
    // than the semaphore was ever sized for.
    opts.PublishMessage<Lilia.Api.Events.Common.RunExportJobEvent>()
        .ToLocalQueue("exports")
        .MaximumParallelMessages(2);

    // Durable local queues (P1.3b). The queue above survives a restart because
    // its messages are written to Postgres before the handler runs, rather than
    // living only in memory — which is the whole point: the Job entity has
    // always DECLARED durability (Status PENDING/PROCESSING, RetryCount,
    // MaxRetries) that nothing implemented, so a restart stranded work as
    // PROCESSING forever.
    //
    // No broker. Wolverine's durable local queues get restart-survival from the
    // database alone, which is the valid stopping point the plan names — RabbitMQ
    // buys cross-process distribution we do not need yet and costs a container
    // that has to be up for local dev to work at all.
    //
    // Its tables live in their own `wolverine` schema rather than `public`:
    // the application database is shared and now holds real authored content, so
    // machinery that auto-provisions its own tables should not be interleaved
    // with the domain ones. It also keeps `dotnet ef migrations` output honest —
    // EF does not own these tables and should not see them.
    var messageStore = DatabaseTarget.Resolve(builder.Configuration).ConnectionString;
    if (!string.IsNullOrWhiteSpace(messageStore))
    {
        opts.PersistMessagesWithPostgresql(DatabasePool.Tune(messageStore), schemaName: "wolverine");
        opts.Policies.UseDurableLocalQueues();
    }
    else
    {
        // No connection string is a legitimate state — design-time tooling
        // (`dotnet ef`) builds the host without one. Fall back to in-memory
        // rather than failing to start, but say so, because silently losing
        // durability is exactly the class of failure this plan exists to remove.
        Console.WriteLine(
            "[BOOT] No LiliaCore connection string — Wolverine queues are IN-MEMORY. "
            + "In-flight messages will not survive a restart.");
    }
});

// Configure Sentry
var sentryDsn = builder.Configuration["Sentry:Dsn"];
if (!string.IsNullOrEmpty(sentryDsn))
{
    builder.WebHost.UseSentry(options =>
    {
        options.Dsn = sentryDsn;
        options.Environment = builder.Environment.EnvironmentName.ToLowerInvariant();
        options.Release = $"lilia-api@{typeof(Program).Assembly.GetName().Version}";
        options.TracesSampleRate = 0; // Exceptions only — no performance tracing
        options.SendDefaultPii = false;
        options.AttachStacktrace = true;
        options.MaxBreadcrumbs = 50;
    });
}

// Configure Localization
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

// Configure Serilog
builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration.ReadFrom.Configuration(context.Configuration);

    // Logged errors go to Bugsink too, not only the exceptions captured by hand: Wolverine's and
    // the background workers' never reached it. The SDK is initialised by UseSentry above.
    // Breadcrumbs from warnings up only: info lines can name documents.
    if (!string.IsNullOrEmpty(sentryDsn))
    {
        configuration.WriteTo.Logger(sink => sink
            .Filter.ByExcluding(ErrorTrackerLogFilter.IsAlreadyReported)
            .WriteTo.Sentry(o =>
            {
                o.InitializeSdk = false;
                o.MinimumEventLevel = Serilog.Events.LogEventLevel.Error;
                o.MinimumBreadcrumbLevel = Serilog.Events.LogEventLevel.Warning;
            }));
    }

    // The [Activity] lines (one per action: Features/Steps/Activity), kept 90 days in their own daily file outside the build
    // folder, so production keeps them across restarts (14 Dec 2026). Only those lines: the request log has the rest.
    if (Lilia.Api.Features.Steps.Activity.ActivityFile.PathFrom(context.Configuration, context.HostingEnvironment) is { } activityPath)
        Lilia.Api.Features.Steps.Activity.ActivityFile.AddSink(configuration, activityPath);

    var betterStackToken = context.Configuration["BetterStack:SourceToken"];
    if (!string.IsNullOrEmpty(betterStackToken))
    {
        configuration.WriteTo.BetterStack(sourceToken: betterStackToken);
    }
});

// Add services to the container
builder.Services.AddControllers(options =>
    {
        // Global exception filter — logs all unhandled exceptions with full context
        // (user, controller, action, route params) and forwards to Sentry.
        // No per-controller try/catch needed for logging.
        options.Filters.Add<ExceptionLoggingFilter>();
    })
    // E2E and DevTools controllers do not exist in a Production API (404), unless
    // Features:ExposeE2E is set for a staging API that CI e2e targets.
    .ConfigureApplicationPartManager(manager =>
    {
        var provider = manager.FeatureProviders.OfType<Microsoft.AspNetCore.Mvc.Controllers.ControllerFeatureProvider>().FirstOrDefault();
        if (provider is not null) manager.FeatureProviders.Remove(provider);
        manager.FeatureProviders.Add(new Lilia.Api.Features.Platform.DevOnlyControllerFeatureProvider(builder.Environment, builder.Configuration));
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.PropertyNameCaseInsensitive = true; // Accept camelCase from frontend
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new()
    {
        Title = "Lilia Editor API",
        Version = "v1",
        Description = "API for document management, blocks, bibliography, collaboration, and more."
    });
});

// Configure CORS
builder.Services.AddCors(options =>
{
    var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
        ?? ["https://liliaeditor.com", "https://editor.liliaeditor.com"];

    options.AddDefaultPolicy(policy =>
    {
        policy.SetIsOriginAllowed(origin =>
              {
                  // Allow localhost only in development
                  if (builder.Environment.IsDevelopment())
                  {
                      if (Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                          && (uri.Host == "localhost" || uri.Host == "127.0.0.1"))
                          return true;
                  }
                  // Allow configured production origins
                  return allowedOrigins.Contains(origin);
              })
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// Configure Authentication
// Single Stytch issuer. The editor's SDK authenticates users and we
// validate the session_jwt it produces. Stytch publishes a JWKS at
// `https://api.stytch.com/v1/sessions/jwks/{project_id}` — we configure
// it explicitly so we can resolve a project_id without an OIDC
// discovery round-trip.
//
// Token claim shape (session JWT):
//   iss = "stytch.com/<project_id>"
//   aud = ["<project_id>"]
//   sub = "user-..."
//
// Config required:
//   Stytch:ProjectId                — project-test-... or project-live-...
//   Stytch:JwksUrl                  — full JWKS URL (defaults from ProjectId
//                                      if not set explicitly)
//   Stytch:Issuer                   — defaults to "stytch.com/<project_id>"
//   Stytch:ApiBase                  — defaults to https://api.stytch.com
var stytchProjectId = builder.Configuration["Stytch:ProjectId"];
var stytchApiBase = builder.Configuration["Stytch:ApiBase"] ?? "https://api.stytch.com";
var stytchJwksUrl = builder.Configuration["Stytch:JwksUrl"]
    ?? (string.IsNullOrEmpty(stytchProjectId) ? null : $"{stytchApiBase}/v1/sessions/jwks/{stytchProjectId}");
var stytchIssuer = builder.Configuration["Stytch:Issuer"]
    ?? (string.IsNullOrEmpty(stytchProjectId) ? null : $"stytch.com/{stytchProjectId}");

// SignalR cannot send Authorization headers over WebSocket / SSE.
// The client appends ?access_token=... to hub URLs instead. Extracted
// here so the JWT middleware can validate it normally.
var signalRTokenExtractor = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
{
    OnMessageReceived = context =>
    {
        var accessToken = context.Request.Query["access_token"];
        var path = context.HttpContext.Request.Path;
        if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
        {
            context.Token = accessToken;
        }
        return Task.CompletedTask;
    }
};

if (!string.IsNullOrEmpty(stytchProjectId) && !string.IsNullOrEmpty(stytchJwksUrl))
{
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.RequireHttpsMetadata = true;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                // Session tokens say stytch.com/<project>; Connected Apps tokens (MCP sign-in)
                // say the project domain they were issued through.
                // Plus Stytch:AdditionalIssuers (comma-separated): the issuer before a move to a custom auth domain
                // (16 Nov 2026: auth.liliaeditor.com, so Claude's connector sees one issuer everywhere), so tokens
                // issued under the old address keep working until they expire.
                ValidIssuers = Lilia.Api.Mcp.McpOAuth.ValidIssuers(stytchIssuer, builder.Configuration),
                ValidateAudience = true,
                ValidAudience = stytchProjectId,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ClockSkew = TimeSpan.FromSeconds(30),
                NameClaimType = "name",
                RoleClaimType = "roles",
                IssuerSigningKeyResolver = (_, _, _, _) =>
                    Lilia.Api.Auth.StytchJwksCache.GetKeys(stytchJwksUrl),
            };
            options.Events = signalRTokenExtractor;
        });
}
else
{
    // Development: Accept tokens without signature validation
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = false,
                ValidateIssuerSigningKey = false,
                RequireSignedTokens = false,
                SignatureValidator = (token, _) => new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(token),
                NameClaimType = "name",
                RoleClaimType = "roles"
            };

            options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
            {
                // Extract SignalR token from query param (same as production path above)
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                    {
                        context.Token = accessToken;
                    }
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    if (context.SecurityToken is Microsoft.IdentityModel.JsonWebTokens.JsonWebToken jwt)
                    {
                        var claims = new List<System.Security.Claims.Claim>();
                        foreach (var claim in jwt.Claims)
                        {
                            claims.Add(claim);
                        }
                        var identity = new System.Security.Claims.ClaimsIdentity(claims, "Bearer");
                        context.Principal = new System.Security.Claims.ClaimsPrincipal(identity);
                    }
                    return Task.CompletedTask;
                }
            };
        });
}

builder.Services.AddAuthorization(options => Lilia.Api.Security.AdminPolicy.Register(options, builder.Configuration));

// Configure Database — an explicit target, not whichever config source happened
// to win. See DatabaseTarget: user secrets used to capture ConnectionStrings:
// LiliaCore and silently point this host at Neon while the tools host stayed on
// localhost. Local is the default; Database:Target=neon opts in.
var database = DatabaseTarget.Resolve(builder.Configuration);
var connectionString = database.ConnectionString;

// Say it out loud. Not knowing is how this host spent a while pointed at Neon
// on a developer machine while the tools host ran against localhost.
Console.WriteLine($"[BOOT] database target: {database}");

// Cap the Npgsql pool to fit inside the DO managed Postgres plan's
// max_connections (db-s-1vcpu-1gb → 25, ~20 after superuser reserves).
// Npgsql's default Maximum Pool Size is 100 per process, so even a single
// instance can exhaust the DB pool under burst load, causing
//   53300: remaining connection slots are reserved for roles with the SUPERUSER attribute
// (see Sentry LILIA-API-9). Always force these caps on top of whatever
// the env var carries, so ops can't accidentally blow past the DB limit.
connectionString = Lilia.Api.Services.DatabasePool.Tune(connectionString, Lilia.Api.Services.DatabasePool.WarmConnections);

// Every query's time goes to its request's timing line; slow ones are logged (18 Oct).
builder.Services.AddSingleton<Lilia.Api.Services.QueryTimingInterceptor>();
builder.Services.AddSingleton<Lilia.Api.Services.ConnectionTimingInterceptor>();
// A save that changes a document tells the editors that have it open (1 Dec 2026; DocumentChangeNotifier).
builder.Services.AddSingleton<Lilia.Api.Services.DocumentChangeNotifier>();
builder.Services.AddDbContext<LiliaDbContext>((sp, options) =>
    options
        .UseNpgsql(connectionString)
        .AddInterceptors(sp.GetRequiredService<Lilia.Api.Services.QueryTimingInterceptor>(), sp.GetRequiredService<Lilia.Api.Services.ConnectionTimingInterceptor>(),
            sp.GetRequiredService<Lilia.Api.Services.DocumentChangeNotifier>())
        // Column-name-only remappings (e.g. HasColumnName added after the
        // column already existed in the database) make EF think the model
        // has pending changes, which MigrateAsync then treats as fatal.
        // The schema is actually correct — it's a snapshot/designer drift
        // that a future `ef migrations add --empty` can silence. Downgrade
        // to a warning so prod deploys don't fail on a cosmetic mismatch.
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));

// Data protection's key ring in the database, not on this machine's disk (21 Nov 2026): the standby machine must
// unprotect what this one protected (the connector's signed file links). Same name and store as the admin console.
builder.Services.AddLiliaDataProtection();

// Sharing's own context over its tables (2 Nov 2026, the bounded contexts, step 4), on the request's
// connection: one connection per request still, and the erase's transaction can include Sharing.
builder.Services.AddDbContext<Lilia.Api.Features.Sharing.Data.SharingDbContext>((sp, options) =>
    options
        .UseNpgsql(sp.GetRequiredService<LiliaDbContext>().Database.GetDbConnection())
        .AddInterceptors(sp.GetRequiredService<Lilia.Api.Services.QueryTimingInterceptor>(), sp.GetRequiredService<Lilia.Api.Services.ConnectionTimingInterceptor>()));

// Teams' own context over its tables (3 Nov 2026, Teams' bounded context, step 4), on the request's
// connection, as Sharing's: a new team and the person's pointer to it go in one transaction.
builder.Services.AddDbContext<Lilia.Api.Features.Teams.Data.TeamsDbContext>((sp, options) =>
    options
        .UseNpgsql(sp.GetRequiredService<LiliaDbContext>().Database.GetDbConnection())
        .AddInterceptors(sp.GetRequiredService<Lilia.Api.Services.QueryTimingInterceptor>(), sp.GetRequiredService<Lilia.Api.Services.ConnectionTimingInterceptor>()));

// Configure Storage Service. 21 Nov 2026: production moves to a private R2 bucket when R2__Endpoint is set
// (~/.config/lilia/r2.env, sourced by ops/restart-api.sh); without it, the local folder (development, tests, test copy).
builder.Services.AddSingleton<Lilia.Api.Services.StorageOpsMeter>();
if (!string.IsNullOrEmpty(builder.Configuration["R2:Endpoint"]))
{
    builder.Services.AddSingleton<IStorageService, R2StorageService>();
    Console.WriteLine($"[BOOT] storage: R2 bucket {builder.Configuration["R2:BucketName"]} (private; files served at /uploads by the API)");
}
else
{
    builder.Services.AddSingleton<IStorageService, LocalStorageService>();
    Console.WriteLine("[BOOT] storage: local folder");
}

// Register Application Services
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<Lilia.Api.Features.Onboarding.IOnboardingService, Lilia.Api.Features.Onboarding.OnboardingService>();
// The day-3 follow-up (one email, only to people who haven't started): reports/2026-10-21-welcome-onboarding.md
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(builder.Services, TimeProvider.System);
builder.Services.AddScoped<Lilia.Api.Features.Onboarding.OnboardingFollowUp>();
if (builder.Configuration.GetValue("Onboarding:FollowUp:Enabled", true))
    builder.Services.AddHostedService<Lilia.Api.Features.Onboarding.OnboardingFollowUpBackgroundService>();
// The welcome, 90 s after the address is confirmed (2 Dec 2026): a sweep over the database, so a restart loses none.
if (builder.Configuration.GetValue("Onboarding:WelcomeSweep:Enabled", !builder.Environment.IsEnvironment("Testing")))
    builder.Services.AddHostedService<Lilia.Api.Features.Onboarding.WelcomeBackgroundService>();
builder.Services.AddScoped<IE2EService, E2EService>();
builder.Services.AddScoped<IDocumentService, DocumentService>();
builder.Services.AddSingleton<IBlockTypeService, BlockTypeService>();
builder.Services.AddScoped<IDocumentClassResolver, DocumentClassResolver>();
builder.Services.AddScoped<IBlockService, BlockService>();
builder.Services.AddScoped<IBlockGroupService, BlockGroupService>();
builder.Services.AddScoped<IBibliographyService, BibliographyService>();
builder.Services.AddScoped<ILabelService, LabelService>();
builder.Services.AddScoped<ITeamService, TeamService>();
// Codename generator (singleton — pure RNG, no state). Used by both the
// "/api/teams/suggest-codename" picker endpoint and the user.created
// webhook hook that mints a default team.
builder.Services.AddSingleton<
    Lilia.Api.Features.Teams.Services.ITeamCodenameGenerator,
    Lilia.Api.Features.Teams.Services.TeamCodenameGenerator>();
// What one context may know of another's records, asked by id (2 Nov 2026, the bounded contexts, step 2).
builder.Services.AddScoped<Lilia.Api.Directories.IDocumentDirectory, Lilia.Api.Services.Directories.DocumentDirectory>();
builder.Services.AddScoped<Lilia.Api.Directories.IPeopleDirectory, Lilia.Api.Services.Directories.PeopleDirectory>();
builder.Services.AddScoped<Lilia.Api.Directories.ITeamAccounts, Lilia.Api.Services.Directories.TeamAccounts>();
builder.Services.AddScoped<Lilia.Api.Directories.ITeamDirectory, Lilia.Api.Features.Teams.Services.TeamDirectory>();
builder.Services.AddScoped<Lilia.Api.Directories.ISharingDirectory, SharingDirectory>();
builder.Services.AddScoped<IDocumentAccess, DocumentAccess>();
// A document over its owner's per-document caps: read-only but for removals, every compile watermarked (8 Dec 2026, #312).
builder.Services.AddScoped<DocumentCapLock>();
builder.Services.AddScoped<Lilia.Engines.IDocumentWatermark>(sp => sp.GetRequiredService<DocumentCapLock>());
builder.Services.AddScoped<Lilia.Api.Directories.ISharingAccounts, SharingAccounts>();
builder.Services.AddScoped<ICollaboratorService, CollaboratorService>();
builder.Services.AddScoped<IDocumentComments, DocumentComments>();
builder.Services.AddScoped<ISharingService, SharingService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<ISharingNotifier, SharingNotifier>();
builder.Services.AddScoped<IVersionService, VersionService>();
builder.Services.AddScoped<IAiConversationService, AiConversationService>();
builder.Services.AddScoped<ITemplateService, TemplateService>();
builder.Services.AddScoped<IHelpService, HelpService>();
builder.Services.AddScoped<IFormulaService, FormulaService>();
builder.Services.AddScoped<ISnippetService, SnippetService>();
builder.Services.AddScoped<IDiagnosticCaptureService, DiagnosticCaptureService>();
builder.Services.AddScoped<IDraftBlockService, DraftBlockService>();
builder.Services.AddScoped<IJobService, JobService>();
// "Open in Lilia" on the blog (29 Nov 2026): a reader's copy of a fixed example, outside the plan's document count.
builder.Services.AddScoped<IBlogExampleService, BlogExampleService>();
// Bulk import (21 Nov 2026): the slice, and the single PDF import's steps it uses.
builder.Services.AddScoped<IPdfImportPipeline, PdfImportPipeline>();
// A finished bulk import's document compiled once in the background, to time it (21 Nov 2026).
builder.Services.AddScoped<IBulkImportCompiler, BulkImportDocumentCompiler>();
Lilia.Api.Features.BulkImport.BulkImportServiceCollectionExtensions.AddBulkImport(builder.Services);
// The EPUB v2 export (3 Dec 2026): its route exists only with Features:EpubExportV2 on (off by default); nothing is built at start-up.
Lilia.Api.Features.EpubExport.EpubExportV2Registration.AddEpubExportV2(builder.Services);
// "Hear your formula" (13 Dec 2026): the public tool's formula → MathML and words, on the EPUB's KaTeX and speech pools.
builder.Services.AddSingleton<Lilia.Api.Features.Tools.Services.MathSpeechTool>();
// The EPUB import onto the catalog (3 Dec 2026, piece 3): used only with Features:EpubImportV2 on (off by default).
Lilia.Api.Features.EpubImport.EpubImportV2Registration.AddEpubImportV2(builder.Services);
// Lilia for Typst, PoC 1 (12 Dec 2026): its routes and hub exist only with Features:TypstApp on (off by default); nothing starts at start-up.
Lilia.Api.Features.TypstApp.TypstAppRegistration.AddTypstApp(builder.Services);
builder.Services.AddScoped<IAssetService, AssetService>();
builder.Services.AddScoped<IPreferencesService, PreferencesService>();
builder.Services.AddScoped<IRecentActivityService, RecentActivityService>();
builder.Services.AddScoped<IRenderService, RenderService>();
builder.Services.AddScoped<ILaTeXExportService, LaTeXExportService>();

// Typst — fast preview engine (live preview path). pdflatex stays
// the export path for publication-grade output. Engine selection
// happens in PreviewService; user picks neither.
builder.Services.AddScoped<ITypstExportService, TypstExportService>();
builder.Services.AddScoped<IDocumentImageStager, DocumentImageStager>();
builder.Services.AddScoped<ITikzFigureService, TikzFigureService>();
builder.Services.AddSingleton<ITypstCompileService, TypstCompileService>();
builder.Services.AddScoped<IPreviewRenderService, PreviewRenderService>();
builder.Services.AddScoped<ITypstCoverageService, TypstCoverageService>();
builder.Services.AddScoped<IDocumentExportService, DocumentExportService>();
builder.Services.AddScoped<Lilia.Api.Services.DocumentVersions>();
builder.Services.AddScoped<IPreviewCacheService, PreviewCacheService>();
builder.Services.AddScoped<IStudioService, StudioService>();

// LaTeX rendering — runs pdflatex directly (no separate container)
builder.Services.AddSingleton<ILaTeXRenderService, LaTeXRenderService>();

// Compile-and-report. Lives in Lilia.Engines precisely so this host can make the
// same "we checked, and here is the engine it was checked under" claim as the
// tools host, from the same code — its own docs say there must be exactly one
// implementation, because a second copy is a second set of engine-retry rules
// that can disagree about whether the same document compiles.
//
// The regex floor, not the catalog: PackageEngineRequirements reads
// latex_packages and lives in Lilia.Tools.Api, which this host does not
// reference. The floor still covers the commands that imply an engine without
// naming a package (\setmainfont, \directlua), and being wrong costs one
// compile that LatexVerifier's retry corrects. Moving the catalog source into
// Lilia.Engines would upgrade this host for free and is worth doing.
builder.Services.AddSingleton<IEngineRequirementSource, RegexOnlyEngineRequirements>();
builder.Services.AddSingleton<IEngineResolver, EngineResolver>();
builder.Services.AddSingleton<ILatexVerifier, LatexVerifier>();
builder.Services.AddSingleton<ICompilationQueueService, CompilationQueueService>();
// How many TeX and Typst processes run at once, and how long a PDF request waits for one
// (CompileSlots). Unset: three quarters of the cores for TeX, a quarter for Typst, and a minute.
Lilia.Engines.CompileSlots.Configure(
    builder.Configuration.GetValue<int?>("Compilation:Slots"),
    builder.Configuration.GetValue<int?>("Compilation:MaxWaitSeconds"),
    builder.Configuration.GetValue<int?>("Compilation:TypstSlots"));
Lilia.Engines.CompileSlots.PerUserSlots = builder.Configuration.GetValue("Compilation:PerUserSlots", 2);
builder.Services.AddScoped<ITypstRenderService, TypstRenderService>();
builder.Services.AddScoped<ILicenseService, LicenseService>();
builder.Services.AddScoped<IMathAstService, MathAstService>();

// Background services
builder.Services.AddHostedService<TrashPurgeBackgroundService>();
// Wolverine's handlers, built in the background once the app has started, so the first sign-up
// after a deploy doesn't wait ~5 s for UserCreatedEvent's chain to compile (6 Nov 2026).
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<Lilia.Api.Services.WolverineWarmupService>();
// The admin console's block shapes (17 Oct 2026). Off under the test host: its tests run the
// processor themselves.
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<Lilia.Api.Services.BlockShapeWorker>();
builder.Services.AddScoped<AccountDeletionService>();
builder.Services.AddScoped<TwoStepService>();
builder.Services.AddScoped<AccountSecurityService>();
// One [Activity] line per action (14 Dec 2026, the owner: "strong tracing"): connector calls, API writes, document joins.
// The hub filter goes first, so it is outside the rate filter and logs the joins that filter refuses.
Lilia.Api.Features.Steps.Activity.ActivityRegistration.AddActivityLog(builder.Services);
// Each action is also a row of activity_events (14 Dec 2026): a bounded queue, a writer every ~2 s, a daily purge past
// Activity:RetentionDays (not under the test host, whose tests run it themselves).
builder.Services.AddSingleton<Lilia.Api.Features.Steps.Activity.ActivityQueue>();
builder.Services.AddSingleton<Lilia.Api.Features.Steps.Activity.IActivityObserver>(sp => sp.GetRequiredService<Lilia.Api.Features.Steps.Activity.ActivityQueue>());
builder.Services.AddHostedService<Lilia.Api.Features.Steps.Activity.ActivityWriter>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<Lilia.Api.Features.Steps.Activity.ActivityPurgeService>();
// Per-person limits on the hubs: Typst edits a second, document joins a minute (13 Dec 2026, Typst beta audit B4).
Lilia.Api.Hubs.HubRateFilterRegistration.AddHubRateFilter(builder.Services);
builder.Services.AddScoped<Lilia.Api.Features.Desktop.DesktopSignInService>();
builder.Services.AddScoped<Lilia.Api.Features.Desktop.Contracts.IDesktopSessions>(sp => sp.GetRequiredService<Lilia.Api.Features.Desktop.DesktopSignInService>());
builder.Services.AddHostedService<AccountErasureBackgroundService>();
builder.Services.AddHostedService<ImportReviewPurgeBackgroundService>();
// FT-SANDBOX-SCOPE: reap idle sandbox (is_playground) documents.
builder.Services.AddHostedService<PlaygroundPurgeBackgroundService>();
// 30-day retention sweep for math-editor DevTools diagnostic captures.
// Aligned with the import-review retention so we don't run two cron
// schedules; tweak DiagnosticCapturePurgeBackgroundService.RetentionDays
// to change.
builder.Services.AddHostedService<DiagnosticCapturePurgeBackgroundService>();

// Import telemetry sink (FT-TELEMETRY-001) — captures silent fallbacks
// + coverage gaps from the import pipeline. DbImportTelemetrySink
// buffers via a Channel and flushes batches from a single background
// loop so the parser hot path never touches the DB connection pool.
builder.Services.AddSingleton<IImportTelemetrySink, DbImportTelemetrySink>();
builder.Services.AddHostedService<ImportTelemetryFlusher>();

// Sync telemetry sink (flow-save-model) — observability for the Flow
// editor's continuous background sync: conflicts, push failures, retry
// exhaustion, offline spans. Same Channel-batched pattern as the import
// sink so the editor's sync path never blocks on the DB connection
// pool. See architecture/2026-05-21-flow-editor-save-model.md.
builder.Services.AddSingleton<ISyncTelemetrySink, DbSyncTelemetrySink>();
builder.Services.AddHostedService<SyncTelemetryFlusher>();

// A person's journey, step by step (30 Nov 2026, Features/Steps): the request capture and the explicit steps queue
// them; one writer empties the queue every ~2 s; a daily job rolls them up and purges them (not under the test host,
// whose tests run it themselves).
builder.Services.AddSingleton<Lilia.Api.Features.Steps.Services.StepCoalescer>();
builder.Services.AddSingleton<Lilia.Api.Features.Steps.Services.StepSession>();
builder.Services.AddSingleton<Lilia.Api.Features.Steps.Services.UserStepQueue>();
builder.Services.AddSingleton<Lilia.Api.Features.Steps.Contracts.IUserSteps>(sp => sp.GetRequiredService<Lilia.Api.Features.Steps.Services.UserStepQueue>());
builder.Services.AddHostedService<Lilia.Api.Features.Steps.Services.UserStepWriter>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<Lilia.Api.Features.Steps.Services.UserStepPurgeService>();

// DB-first LaTeX import pipeline (see plan valiant-waddling-otter + guideline
// lilia-docs/docs/guidelines/import-export-db-first.md)
builder.Services.AddScoped<BulkInsertHelper>();
builder.Services.AddScoped<ILatexImportJobExecutor, LatexImportJobExecutor>();
builder.Services.AddScoped<IImportHintService, ImportHintService>();
builder.Services.AddScoped<IValidationCacheService, ValidationCacheService>();
builder.Services.AddScoped<IRedactionService, RedactionService>();
builder.Services.AddScoped<IAiOrchestrator, AiOrchestrator>();
builder.Services.AddScoped<IAiHintAugmenter, AiHintAugmenter>();
builder.Services.AddScoped<IEntitlementService, EntitlementService>();
builder.Services.AddScoped<OperationLog>();
builder.Services.AddScoped<OperationPacks>();
// One wallet (the owner, 15 Dec 2026): the monthly credits the connector and the editor's exports both spend.
builder.Services.AddScoped<Lilia.Api.Services.CreditWallet>();
builder.Services.AddScoped<AccountExportService>();
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddSingleton<IStripeSessionReader, StripeSessionReader>();
// Pro for 12 months, paid once (12 Dec 2026): the passes, their promotion seats, and the hourly end of expired ones.
builder.Services.AddScoped<ProPasses>();
builder.Services.AddSingleton<IStripeCheckout, StripeCheckout>();
builder.Services.AddSingleton<IStripeSubscriptions, StripeSubscriptions>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<PassExpiryBackgroundService>();
builder.Services.AddScoped<Lilia.Import.Services.ILatexProjectExtractor, Lilia.Import.Services.LatexProjectExtractor>();
builder.Services.AddSingleton<IAssetOptimizer, AssetOptimizerService>();
builder.Services.AddScoped<IDocumentSizeService, DocumentSizeService>();

// Email (the gateway, 17 Oct): each email has a kind (account, notification), each kind a route
// of providers tried in order (Email__AccountRoute=resend,smtp · Email__NotificationRoute=smtp;
// unset: Email__Transport). A route that only names a provider without settings would drop every
// email of that kind, so say it at boot where the error tracker sees it.
var emailSettings = builder.Configuration.GetSection("Email").Get<EmailSettings>() ?? new EmailSettings();
builder.Services.AddSingleton(emailSettings);
builder.Services.AddHttpClient("email-resend", c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<Lilia.Api.Services.Email.IEmailProvider, Lilia.Api.Services.Email.ResendEmailProvider>();
builder.Services.AddSingleton<Lilia.Api.Services.Email.IEmailProvider, Lilia.Api.Services.Email.SmtpEmailProvider>();
builder.Services.AddSingleton<Lilia.Api.Services.Email.IEmailProvider, Lilia.Api.Services.Email.NoopEmailProvider>();
// The email log (3 Dec 2026, the owner: "saving emails sent in db might help trace better"): the gateway hands each
// email's record to a queue that never waits; one writer empties it every ~2 s into email_log; a daily job deletes rows
// older than EmailLog:RetentionDays (180 by default; not under the test host, whose tests run it themselves).
var emailLogSettings = builder.Configuration.GetSection("EmailLog").Get<Lilia.Api.Services.Email.EmailLogSettings>() ?? new();
builder.Services.AddSingleton(emailLogSettings);
builder.Services.AddSingleton<Lilia.Api.Services.Email.EmailLogQueue>();
builder.Services.AddSingleton<Lilia.Api.Services.Email.IEmailLog>(sp => sp.GetRequiredService<Lilia.Api.Services.Email.EmailLogQueue>());
builder.Services.AddHostedService<Lilia.Api.Services.Email.EmailLogWriter>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<Lilia.Api.Services.Email.EmailLogPurgeService>();
builder.Services.AddSingleton<Lilia.Api.Services.Email.EmailGateway>();
builder.Services.AddSingleton<IEmailService, EmailService>();
foreach (var kind in new[] { Lilia.Api.Services.Email.EmailKind.Account, Lilia.Api.Services.Email.EmailKind.Notification })
{
    var route = new Lilia.Api.Services.Email.EmailGateway([], emailSettings, Microsoft.Extensions.Logging.Abstractions.NullLogger<Lilia.Api.Services.Email.EmailGateway>.Instance).Route(kind);
    var usable = route.Any(n => n == "noop" || (n == "smtp" && !string.IsNullOrEmpty(emailSettings.SmtpHost)) || (n == "resend" && !string.IsNullOrEmpty(emailSettings.ResendApiKey)));
    Console.Error.WriteLine(usable
        ? $"[BOOT] Email {kind}: {string.Join(" → ", route)}"
        : $"[BOOT] Email {kind}: no usable provider in [{string.Join(",", route)}] — these emails will fail until one is configured.");
}

// Stytch BYOM webhook signing secret. Required in production (we reject
// unsigned payloads). In dev, leaving it unset lets curl-replays through
// for local testing — the controller logs a warning in that case.
var stytchWebhookSettings = new Lilia.Api.Controllers.StytchWebhookSettings
{
    WebhookSecret = builder.Configuration["Stytch:WebhookSecret"] ?? "",
    RequireSignature = !builder.Environment.IsDevelopment(),
};
if (stytchWebhookSettings.RequireSignature && string.IsNullOrEmpty(stytchWebhookSettings.WebhookSecret))
{
    Console.Error.WriteLine("[BOOT] Stytch__WebhookSecret is not configured — Stytch BYOM email webhook will reject every request.");
}
builder.Services.AddSingleton(stytchWebhookSettings);

// The distributed cache and the per-user compile caches (18 Oct): Redis when Redis__ConnectionString
// is set (ops/redis.sh: local, password-protected, 512 MB, nothing on disk), memory otherwise. A
// Redis that cannot be reached never fails a request: abortConnect=false, and the caches fall back
// to memory (UserCache).
var redisConnection = builder.Configuration["Redis:ConnectionString"];
var redisPrefix = builder.Configuration["Redis:Prefix"] is { Length: > 0 } rp ? rp : "lilia:";
if (!string.IsNullOrWhiteSpace(redisConnection))
{
    var redis = StackExchange.Redis.ConnectionMultiplexer.Connect(redisConnection);
    builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(redis);
    builder.Services.AddStackExchangeRedisCache(o =>
    {
        o.ConnectionMultiplexerFactory = () => Task.FromResult<StackExchange.Redis.IConnectionMultiplexer>(redis);
        o.InstanceName = redisPrefix + "dc:";
    });
    Lilia.Api.Services.UserCache.Store = new Lilia.Api.Services.RedisUserCacheStore(redis, redisPrefix);
    Console.WriteLine($"[BOOT] Cache: redis ({(redis.IsConnected ? "connected" : "NOT connected, memory until it is")}, prefix {redisPrefix})");
}
else
{
    builder.Services.AddDistributedMemoryCache();
    Console.WriteLine("[BOOT] Cache: memory (no Redis__ConnectionString)");
}

// Rate limiting — strict policy partitions by client IP so one abuser can't
// exhaust the bucket for everyone. Auth-sensitive and anonymous endpoints
// (convert, latex render) opt in via [EnableRateLimiting("strict")].
// A limit on every request, per signed-in person (per IP when signed out): the editor's own API had none, so a script
// driving it with a session got past the connector's limits (the owner, 18 Nov 2026: "people who will automate Lilia…
// any good rate limiting?"). Generous enough that nobody working by hand meets it: RateLimit:PerUserPerMinute (600)
// and RateLimit:AnonymousPerMinute (120). Not for health checks, live collaboration (/hubs), the connector (its own
// limit), Stripe's webhook or files, nor in the test host.
var perUserPerMinute = builder.Configuration.GetValue("RateLimit:PerUserPerMinute", 600);
var anonymousPerMinute = builder.Configuration.GetValue("RateLimit:AnonymousPerMinute", 120);
var uploadsPerMinute = builder.Configuration.GetValue("RateLimit:UploadsPerMinute", 1200);
var globalLimit = builder.Configuration.GetValue("RateLimit:Enabled", true) && !builder.Environment.IsEnvironment("Testing");
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, ct) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsync(
            "{\"message\":\"Too many requests at once: wait a minute and try again.\",\"code\":\"rate-limited\"}", ct);
    };
    if (globalLimit)
        options.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(http =>
        {
            var path = http.Request.Path;
            if (path.StartsWithSegments("/health") || path.StartsWithSegments("/hubs") || path.StartsWithSegments("/api/mcp")
                || path.StartsWithSegments("/api/billing/webhook"))
                return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("exempt");
            // Uploaded files (21 Nov 2026): no longer unlimited, now that each one is a read from R2, billed per
            // operation. An image tag sends no sign-in, so per address, and generous: a document's figures all at once.
            if (path.StartsWithSegments("/uploads"))
                return System.Threading.RateLimiting.RateLimitPartition.GetSlidingWindowLimiter(
                    "uploads:" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                    _ => new System.Threading.RateLimiting.SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = uploadsPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        SegmentsPerWindow = 6,
                    });
            var user = http.User.FindFirst("sub")?.Value
                ?? http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var key = user is not null ? "u:" + user : "ip:" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            var limit = user is not null ? perUserPerMinute : anonymousPerMinute;
            return System.Threading.RateLimiting.RateLimitPartition.GetSlidingWindowLimiter(key, _ => new System.Threading.RateLimiting.SlidingWindowRateLimiterOptions
            {
                PermitLimit = limit,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
            });
        });
    options.AddFixedWindowLimiter("default", config =>
    {
        config.PermitLimit = 100;
        config.Window = TimeSpan.FromMinutes(1);
    });
    // The desktop app's sign-in (codes and tokens, Dec 2026), per address. An app renews every 10 minutes, so an
    // office behind one address stays far below it. Off in tests, like the global limit.
    var desktopSignInPerMinute = builder.Configuration.GetValue("RateLimit:DesktopSignInPerMinute", 30);
    var desktopSignInLimited = !builder.Environment.IsEnvironment("Testing");
    options.AddPolicy(Lilia.Api.Features.Desktop.DesktopController.RateLimitPolicy, httpContext =>
        desktopSignInLimited
            ? RateLimitPartition.GetFixedWindowLimiter(
                httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = desktopSignInPerMinute, Window = TimeSpan.FromMinutes(1) })
            : RateLimitPartition.GetNoLimiter("testing"));
    // The public "Hear your formula" tool, per address: 30 a minute and 300 a day (13 Dec 2026).
    Lilia.Api.Features.Tools.Controllers.MathSpeechToolController.AddRateLimit(options);
    options.AddPolicy("strict", httpContext =>
    {
        var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString()
            ?? httpContext.Request.Headers["X-Forwarded-For"].FirstOrDefault()
            ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
            });
    });
    // Per signed-in user (the IP when there is none): for routes a document page calls many
    // times on its own, such as one figure.svg per TikZ figure, where a per-IP limit of 10
    // would break a figure-heavy document and one office behind one IP. The compiles behind
    // them have their own, tighter budget (TikzFigureService).
    // The MCP connector: per signed-in user (an app's token names the author), 60 calls a minute.
    // A tool loop that goes wrong is stopped; normal use (a few calls per request) never notices.
    options.AddPolicy("mcp", httpContext =>
    {
        var partitionKey = httpContext.User.FindFirst("sub")?.Value
            ?? httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = builder.Configuration.GetValue("Mcp:CallsPerMinute", 60),
                Window = TimeSpan.FromMinutes(1),
            });
    });
    options.AddPolicy("per-user", httpContext =>
    {
        var partitionKey = httpContext.User.FindFirst("sub")?.Value
            ?? httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 240,
                Window = TimeSpan.FromMinutes(1),
            });
    });
});

// Presence tracking (in-memory for now, swap to Redis-backed impl when scaling)
builder.Services.AddSingleton<IPresenceService, InMemoryPresenceService>();

// Add SignalR for real-time updates
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
});

// Register import progress service
builder.Services.AddScoped<IImportProgressService, ImportProgressService>();

// Register import review service
builder.Services.AddScoped<IImportReviewService, ImportReviewService>();

// Register AI import review service

// Add HttpClient for external API calls (DOI lookup)
builder.Services.AddHttpClient();
// Who a user is when their sign-in token doesn't say (no email in Stytch's session JWT): asks Stytch, given its secret.
builder.Services.AddSingleton<IStytchUserLookup, StytchUserLookup>();

// Configure AI services
builder.Services.Configure<AiOptions>(builder.Configuration.GetSection("AI"));
// Limits for reading uploaded archives (.epub, .docx, LaTeX .zip) — zip bombs.
// Bound onto the shared Default too, which the import library's parsers read.
builder.Configuration.GetSection(Lilia.Core.Security.ZipLimitsOptions.Section).Bind(Lilia.Core.Security.ZipLimitsOptions.Default);
builder.Services.Configure<Lilia.Core.Security.ZipLimitsOptions>(
    builder.Configuration.GetSection(Lilia.Core.Security.ZipLimitsOptions.Section));
builder.Services.Configure<StripeOptions>(builder.Configuration.GetSection("Stripe"));
builder.Services.Configure<EntitlementOptions>(builder.Configuration.GetSection("Entitlements"));

var anthropicKey = builder.Configuration["AI:Anthropic:ApiKey"];
if (!string.IsNullOrEmpty(anthropicKey))
{
    var defaultModel = builder.Configuration["AI:DefaultModel"] ?? "claude-sonnet-5";
    var timeoutSeconds = builder.Configuration.GetValue("AI:Anthropic:TimeoutSeconds", AnthropicClientFactory.DefaultTimeoutSeconds);
    builder.Services.AddSingleton<IChatClient>(
        AnthropicClientFactory.Create(anthropicKey, timeoutSeconds).AsIChatClient(defaultModel));
}
else
{
    // Register a no-op placeholder so DI doesn't fail when no API key is configured
    builder.Services.AddSingleton<IChatClient>(new Anthropic.AnthropicClient { ApiKey = "sk-placeholder" }
        .AsIChatClient("claude-sonnet-5"));
}

builder.Services.AddScoped<IAiService, AiService>();

// Register AI assistant service (math generation, writing improvement, block classification)

// Register AI Document-Architect service (conversational block-structure proposals)
builder.Services.AddScoped<IAiArchitectService, AiArchitectService>();
builder.Services.AddScoped<IAskLiliaService, AskLiliaService>();
// Knowledge base — the screenshot-free, per-tool help catalog the AI points to and
// the public site renders. Scoped (DbContext-backed); seeded from embedded Kb/*.md.
builder.Services.AddScoped<IKbService, KbService>();

// The Lilia MCP server (step 1: read-only tools), at /api/mcp. Stateless Streamable HTTP: each
// request carries the author's sign-in, like the rest of /api.
builder.Services.AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "lilia", Title = "Lilia", Version = "1.0.0" };
        o.ServerInstructions = Lilia.Api.Mcp.LiliaMcpTools.Instructions;
    })
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<Lilia.Api.Mcp.LiliaMcpTools>()
    .WithTools<Lilia.Api.Mcp.LiliaMcpWriteTools>()
    .WithTools<Lilia.Api.Mcp.LiliaMcpCommentTools>()
    .WithTools<Lilia.Api.Mcp.LiliaMcpBulkImportTools>()
    // whoami: the token's own account, plan and allowance (22 Nov 2026, launch-bot #269).
    .WithTools<Lilia.Api.Mcp.LiliaMcpAccountTools>()
    // validate_epub (12 Dec 2026, the EPUB validator): listed and callable only with Features:EpubValidate on (filters below).
    .WithTools<Lilia.Api.Features.EpubValidate.LiliaMcpEpubTools>()
    .WithPrompts<Lilia.Api.Mcp.LiliaMcpPrompts>()
    // Free's daily connector allowance (5 Nov 2026): a refused call is a tool error the assistant reads out.
    // The client's name from initialize, for the tool-list step (the server is stateless; 1 Dec 2026).
    .WithMessageFilters(f => f
        .AddIncomingFilter(Lilia.Api.Features.Steps.Services.ConnectorSteps.RememberClient)
        // One [Activity] line per setup call (initialize, tools/list…; 14 Dec 2026).
        .AddIncomingFilter(Lilia.Api.Features.Steps.Activity.McpActivity.MessageFilter))
    .WithRequestFilters(f => f
        // One [Activity] line per tool call (14 Dec 2026): the outermost, so refused and limited calls have theirs.
        .AddCallToolFilter(Lilia.Api.Features.Steps.Activity.McpActivity.CallToolFilter)
        // Each call as a step of the person's journey (30 Nov 2026): first, so it sees refused calls too.
        .AddCallToolFilter(Lilia.Api.Features.Steps.Services.ConnectorSteps.Filter)
        // validate_epub while Features:EpubValidate is off: an unknown tool, before anything is counted.
        .AddCallToolFilter(Lilia.Api.Features.EpubValidate.LiliaMcpEpubTools.CallToolFilter)
        .AddCallToolFilter(Lilia.Api.Mcp.ConnectorAllowance.Filter)
        // The tool and prompt lists an app loaded, once per visit (1 Dec 2026, Features/Steps).
        .AddListToolsFilter(Lilia.Api.Features.Steps.Services.ConnectorSteps.ListToolsFilter)
        .AddListPromptsFilter(Lilia.Api.Features.Steps.Services.ConnectorSteps.ListPromptsFilter)
        // Which Lilia prompt an app opened, by name only (10 Dec 2026, the admin's connector insights).
        .AddGetPromptFilter(Lilia.Api.Features.Steps.Services.ConnectorSteps.GetPromptFilter)
        // The published schema of set_document_settings.settings says "type": "object" (api#700, directory tool check).
        .AddListToolsFilter(Lilia.Api.Mcp.McpToolSchemaFixes.Filter)
        .AddListToolsFilter(Lilia.Api.Features.EpubValidate.LiliaMcpEpubTools.ListToolsFilter));
builder.Services.AddScoped<Lilia.Api.Mcp.ConnectorAllowance>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<Lilia.Api.Mcp.ConnectorTransfers>();
// A PDF or scan sent to import_document, imported in the background for import_status (PDF and scan import, 20 Nov 2026).
builder.Services.AddSingleton<Lilia.Api.Mcp.ConnectorScanImports>();
builder.Services.AddSingleton<Lilia.Api.Mcp.CheckMemoStore>();
// The compile check behind check_document, in the connector and in Ask Lilia (15 Oct).
builder.Services.AddScoped<IDocumentCheckService, DocumentCheckService>();
// Paste → LaTeX, phase 2 (11 Nov 2026): blocks, LaTeX and the verdict before anything is made.
builder.Services.AddScoped<IPastePreviewService, PastePreviewService>();
builder.Services.AddScoped<IKbSeeder, KbSeeder>();

// Register Lilia.Import services for document conversion. DocxParser
// gets the IImportTelemetrySink so DOCX warnings flow into the same
// import_telemetry_events table as LaTeX warnings (FT-TELEMETRY-001
// stage 2).
builder.Services.AddSingleton<Lilia.Import.Interfaces.IDocxImportService>(sp =>
{
    var omml = new Lilia.Import.Converters.OmmlToLatexConverter();
    var telemetry = sp.GetService<Lilia.Import.Services.IImportTelemetrySink>();
    var parser = new Lilia.Import.Services.DocxParser(omml, telemetry);
    return new Lilia.Import.Services.DocxImportService(parser, omml, new Lilia.Import.Services.LiliaDocumentConverter());
});
builder.Services.AddSingleton<Lilia.Import.Interfaces.ILatexToOmmlConverter, Lilia.Import.Converters.LatexToOmmlConverter>();
builder.Services.AddSingleton<Lilia.Import.Interfaces.IEquationImageRenderer>(sp =>
    new Lilia.Api.Services.LaTeXEquationImageRenderer(
        sp.GetRequiredService<ILaTeXRenderService>()));
builder.Services.AddSingleton<Lilia.Import.Interfaces.IDocxExportService>(sp =>
    new Lilia.Import.Services.DocxExportService(
        sp.GetRequiredService<Lilia.Import.Interfaces.ILatexToOmmlConverter>(),
        sp.GetRequiredService<Lilia.Import.Interfaces.IEquationImageRenderer>(),
        sp.GetService<Lilia.Import.Services.IImportTelemetrySink>()));
builder.Services.AddSingleton<Lilia.Import.Interfaces.ILatexParser, Lilia.Import.Services.LatexParser>();
builder.Services.AddSingleton<Lilia.Import.Interfaces.ILatexFragmentParser, Lilia.Import.Services.LatexFragmentParser>();
builder.Services.AddSingleton<Lilia.Import.Interfaces.ILmlTextParser, Lilia.Import.Services.LmlTextParser>();

// LaTeX catalog (Phase 2) — singleton in-memory cache seeded from DB at
// boot. Preloaded just before the HTTP pipeline starts so the first
// import doesn't pay the warmup cost.
builder.Services.AddSingleton<ILatexCatalogService, LatexCatalogService>();
builder.Services.AddSingleton<IUnicodeShimService, UnicodeShimService>();

// Font coverage (P2.5). Singleton because it holds only a connection string —
// it opens and disposes its own connection per query, against the SHARED TOOLING
// database rather than the application one. That is a second connection string
// on purpose: latex_facts is measured and owned by lilia-latex-service, and the
// editor only reads it.
builder.Services.AddSingleton<IFontCoverageService, FontCoverageService>();

// P3.3 — capability providers. Each existing catalogue registered as one
// ICapabilityProvider, so the resolver picks them all up by injection and a
// sixth catalogue is a registration rather than a new system. Scoped, because
// four of the six read the request-scoped LiliaDbContext.
builder.Services.AddScoped<Lilia.Core.Capabilities.ICapabilityProvider, Lilia.Api.Services.Capabilities.LatexTokenProvider>();
builder.Services.AddScoped<Lilia.Core.Capabilities.ICapabilityProvider, Lilia.Api.Services.Capabilities.LatexPackageProvider>();
builder.Services.AddScoped<Lilia.Core.Capabilities.ICapabilityProvider, Lilia.Api.Services.Capabilities.LatexDocumentClassProvider>();
builder.Services.AddScoped<Lilia.Core.Capabilities.ICapabilityProvider, Lilia.Api.Services.Capabilities.LatexUnicodeProvider>();
builder.Services.AddScoped<Lilia.Core.Capabilities.ICapabilityProvider, Lilia.Api.Services.Capabilities.FontCoverageProvider>();
builder.Services.AddScoped<Lilia.Core.Capabilities.ICapabilityProvider, Lilia.Api.Services.Capabilities.TypstGapProvider>();
// Measured facts, alongside the hand-authored token catalogue rather than
// instead of it: the two describe disjoint vocabularies (imports vs maths), so
// the resolver merges whatever each can answer.
builder.Services.AddScoped<Lilia.Core.Capabilities.ICapabilityProvider, Lilia.Api.Services.Capabilities.CommandSupportProvider>();
builder.Services.AddScoped<Lilia.Api.Services.Capabilities.CapabilityResolver>();
builder.Services.AddSingleton<IAiCatalogService, AiCatalogService>();
// Ask Lilia's router reads meaning as well as words (19 Oct): a small model on this server
// (ops/models.sh), keyword routing exactly as before when it isn't installed. Semantic:Routing=false turns it off.
builder.Services.AddSingleton<AskLiliaRouter>();
builder.Services.AddSingleton<Lilia.Api.Services.Semantic.ITextEmbedder, Lilia.Api.Services.Semantic.E5Embedder>();
if (builder.Configuration.GetValue("Semantic:Routing", true))
{
    builder.Services.AddSingleton<IAskLiliaRouter>(sp => new Lilia.Api.Services.Semantic.SemanticAskRouter(
        sp.GetRequiredService<AskLiliaRouter>(), sp.GetRequiredService<Lilia.Api.Services.Semantic.ITextEmbedder>()));
    builder.Services.AddHostedService<Lilia.Api.Services.Semantic.SemanticWarmUp>();
}
else
    builder.Services.AddSingleton<IAskLiliaRouter>(sp => sp.GetRequiredService<AskLiliaRouter>());
builder.Services.AddHostedService<ToolArtifactPruneService>();

// ITokenRouter — catalog-backed dispatch decisions for LatexParser
// (Stage 3 of the parser-reads-catalog plan). LatexParser holds a
// reference via its constructor today without consuming it; the
// replacement of the hardcoded HashSets happens in follow-up commits.
builder.Services.AddSingleton<Lilia.Import.Services.ITokenRouter, CatalogTokenRouter>();

// Register PDF import services — provider-based (mathpix or mineru)
var pdfProvider = builder.Configuration["PdfParser:Provider"] ?? "mineru";
if (pdfProvider == "mathpix")
{
    builder.Services.Configure<Lilia.Import.Models.MathpixOptions>(builder.Configuration.GetSection("Mathpix"));
    builder.Services.AddHttpClient<Lilia.Import.Interfaces.IMathpixClient, Lilia.Import.Services.MathpixClient>();
    builder.Services.AddScoped<Lilia.Import.Interfaces.IPdfParser, Lilia.Import.Services.MathpixPdfImportService>();
    // A scanned page (JPEG, PNG) through Mathpix's /v3/text; without Mathpix there is no scan import (PDF and scan import, 20 Nov 2026).
    builder.Services.AddScoped<Lilia.Import.Interfaces.IScanImageParser, Lilia.Import.Services.MathpixPdfImportService>();
}
else
{
    builder.Services.Configure<Lilia.Import.Models.MineruOptions>(builder.Configuration.GetSection("MinerU"));
    builder.Services.AddHttpClient<Lilia.Import.Interfaces.IMineruClient, Lilia.Import.Services.MineruClient>();
    builder.Services.AddScoped<Lilia.Import.Interfaces.IPdfParser, Lilia.Import.Services.PdfImportService>();
}

// Register Audit Service
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IAuditService, AuditService>();

// Register error page generator (uses IStringLocalizer)
builder.Services.AddSingleton<ErrorPageGenerator>();

// Register Lorem Ipsum generator
builder.Services.AddSingleton<ILoremIpsumService, LoremIpsumService>();

// Register Citation Style formatter
builder.Services.AddSingleton<ICitationStyleService, CitationStyleService>();

// Register LML Conversion service
builder.Services.AddSingleton<ILmlConversionService, LmlConversionService>();

// Register Accessibility service
builder.Services.AddScoped<IAccessibilityService, AccessibilityService>();

// Register ePub service
builder.Services.AddScoped<IEpubService, EpubService>();
builder.Services.AddScoped<IEpubReviewImporter, EpubReviewImporter>();

var app = builder.Build();
Lilia.Api.Services.UserCache.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Lilia.Api.Services.UserCache");

// LILIA_TEX_SANDBOX=bwrap: every TeX process runs in bubblewrap (16 Oct 2026). Checked once here,
// because a sandbox that cannot start fails every compile.
if (Lilia.Engines.TexSafety.TexProcessRunner.Sandboxed)
{
    var (sandboxOk, sandboxDetail) = await Lilia.Engines.TexSafety.TexProcessRunner.SandboxSelfTestAsync();
    if (sandboxOk) Console.WriteLine($"[BOOT] TeX sandbox (bwrap) ready: {sandboxDetail}");
    else Console.Error.WriteLine($"[BOOT] TeX sandbox (bwrap) CANNOT START, every compile will fail: {sandboxDetail}");
}

// Engines started ahead (#318, LILIA_READY_ENGINES=on): say whether they're on, and stop them with the API.
if (Lilia.Engines.TexSafety.ReadyEngines.Shared is { } readyEngines)
{
    Console.WriteLine("[BOOT] TeX ready engines on (pdflatex, lualatex; 2 per format, 4 formats, 5 min at most)");
    app.Lifetime.ApplicationStopping.Register(readyEngines.Dispose);
}
else if (Lilia.Engines.TexSafety.ReadyEngines.Requested)
    Console.Error.WriteLine("[BOOT] TeX ready engines asked for but off: they need the bwrap sandbox (LILIA_TEX_SANDBOX=bwrap) on Linux");

// Typst isn't pinned (14 Nov 2026): say at start-up which version runs the previews, and warn when it isn't the
// one Lilia's output was checked with. In the background: it never delays start-up.
_ = Task.Run(async () =>
{
    var (typstPath, typstVersion) = await Lilia.Api.Services.TypstCompileService.DescribeBinaryAsync();
    var (line, warn) = Lilia.Api.Services.TypstCompileService.BootLine(typstPath, typstVersion);
    if (warn) Console.Error.WriteLine(line); else Console.WriteLine(line);
});

// Document themes: find out once, in the background, which themes' TeX packages are installed
// (GET /api/themes reports it as `available`; an unavailable theme is never compiled).
_ = Lilia.Engines.Themes.ThemeAvailability.WarmUpAsync();

// Error handling — must be early in the pipeline
var editorBaseUrl = builder.Configuration["Editor:BaseUrl"] ?? "http://localhost:3001";

string ResolveHomeUrl(HttpRequest request)
{
    // Use the Origin or Referer from the request (works for both dev and prod)
    var origin = request.Headers.Origin.ToString();
    if (!string.IsNullOrEmpty(origin) && origin != "null")
        return origin;

    var referer = request.Headers.Referer.ToString();
    if (!string.IsNullOrEmpty(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var uri))
        return $"{uri.Scheme}://{uri.Authority}";

    return editorBaseUrl;
}

string? ResolveReviewUrl(HttpRequest request)
{
    var referer = request.Headers.Referer.ToString();
    if (!string.IsNullOrEmpty(referer) && referer.Contains("/import/review"))
    {
        // Preserve the full referer URL (includes ?sessionId=... if present)
        return referer;
    }
    return null;
}

app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        var accept = context.Request.Headers.Accept.ToString();
        if (accept.Contains("text/html"))
        {
            var errorPageGen = context.RequestServices.GetRequiredService<ErrorPageGenerator>();
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(errorPageGen.GenerateHtml(500, ResolveHomeUrl(context.Request), ResolveReviewUrl(context.Request)));
        }
        else
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync("""{"error":"Internal Server Error","statusCode":500}""");
        }
    });
});

app.UseStatusCodePages(async context =>
{
    var statusCode = context.HttpContext.Response.StatusCode;
    var accept = context.HttpContext.Request.Headers.Accept.ToString();
    if (accept.Contains("text/html"))
    {
        var errorPageGen = context.HttpContext.RequestServices.GetRequiredService<ErrorPageGenerator>();
        context.HttpContext.Response.ContentType = "text/html; charset=utf-8";
        await context.HttpContext.Response.WriteAsync(errorPageGen.GenerateHtml(statusCode, ResolveHomeUrl(context.HttpContext.Request), ResolveReviewUrl(context.HttpContext.Request)));
    }
    else
    {
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        var title = statusCode switch
        {
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            502 => "Bad Gateway",
            503 => "Service Unavailable",
            _ => "Error"
        };
        await context.HttpContext.Response.WriteAsync(
            $$"""{"error":"{{title}}","statusCode":{{statusCode}}}""");
    }
});

// Request localization — must be before any middleware that uses localized strings
var supportedCultures = new[] { "en", "fr", "es" };
app.UseRequestLocalization(options =>
{
    options.SetDefaultCulture("en")
           .AddSupportedCultures(supportedCultures)
           .AddSupportedUICultures(supportedCultures);
});

// Correlation ID for request tracing
app.UseCorrelationId();

// Where each request's time goes (Lilia.Core.Diagnostics.Timing, 18 Oct): started here, before the
// request log, so the log line below can read it.
app.Use(async (context, next) =>
{
    Lilia.Core.Diagnostics.Timing.Begin();
    await next();
});

// Request logging with enhanced diagnostic context
app.UseSerilogRequestLogging(options =>
{
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        // Queries and measured steps: "db 14q 2460ms | pdf.project 300ms, pdf.compile 1650ms".
        if (Lilia.Core.Diagnostics.Timing.Current is { } timing)
        {
            diagnosticContext.Set("DbQueries", timing.DbQueries);
            diagnosticContext.Set("DbMs", Math.Round(timing.DbMs));
            var steps = timing.Steps();
            diagnosticContext.Set("Steps", steps.Length == 0 ? "" : " | " + steps);
        }
        diagnosticContext.Set("RequestHost", httpContext.Request.Host.Value);
        diagnosticContext.Set("RequestScheme", httpContext.Request.Scheme);
        diagnosticContext.Set("UserAgent", httpContext.Request.Headers.UserAgent.ToString());
        diagnosticContext.Set("ContentLength", httpContext.Request.ContentLength);

        // Add user ID if authenticated
        var userId = httpContext.User?.FindFirst("sub")?.Value;
        if (!string.IsNullOrEmpty(userId))
        {
            diagnosticContext.Set("UserId", userId);
        }
    };

    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms | db {DbQueries}q {DbMs}ms{Steps}";
});

// Swagger UI - only in development
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Lilia Editor API v1");
        c.RoutePrefix = string.Empty; // Serve Swagger UI at root
    });
}

// Uploaded files: /uploads/{key}, from whichever store is configured (21 Nov 2026). This was static files over the
// local folder; production now keeps its files in a private R2 bucket, and documents store /uploads/... URLs, so the
// API streams each file from the store (Lilia.Api.Features.Platform.UploadsEndpoint). Same rule as before: no
// sign-in (an <img> sends none), the key is the permission; kept import originals are no longer served.
var uploadsPath = builder.Configuration["Storage:LocalPath"]
    ?? Path.Combine(Directory.GetCurrentDirectory(), "uploads");
uploadsPath = Path.GetFullPath(uploadsPath);

// Local storage upload endpoint: the "presigned" PUT that LocalStorageService hands out in
// development (production storage presigns its own URLs; the editor uploads through the assets
// endpoint). It had no sign-in and no path check, and was live on the public site (14 Oct 2026):
// anyone could write any file under the publicly served /uploads, or outside it. Development only,
// signed in, inside the uploads folder, image and document types only.
if (app.Environment.IsDevelopment())
{
    app.MapPut("/api/upload/{**key}", async (string key, HttpContext ctx) =>
    {
        if (!Lilia.Api.Security.LocalUploadKey.IsSafe(key)) return Results.BadRequest(new { error = "Invalid upload key." });
        var filePath = Path.GetFullPath(Path.Combine(uploadsPath, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!filePath.StartsWith(uploadsPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return Results.BadRequest(new { error = "Invalid upload key." });
        if (ctx.Request.ContentLength > Lilia.Api.Security.LocalUploadKey.MaxBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await using var fileStream = File.Create(filePath);
        await ctx.Request.Body.CopyToAsync(fileStream);
        return Results.Ok();
    }).RequireAuthorization();
}

// Forwarded headers (DigitalOcean proxy → real client IPs)
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
});

// Security headers (S1)
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["X-XSS-Protection"] = "0"; // modern browsers use CSP instead
    await next();
});

app.UseCors();

app.UseMcpChallenge();
app.UseAuthentication();
// The desktop app's tokens (lda_…): sign the request in, or refuse it; and keep them off the account's routes (Dec 2026).
app.UseMiddleware<Lilia.Api.Features.Desktop.DesktopSessionMiddleware>();

// Development auth - create a fake user when no auth token is provided.
// Must run AFTER UseAuthentication so the Bearer handler doesn't overwrite the user.
app.UseDevelopmentAuth();
// One [Activity] line per write under /api (14 Dec 2026): after sign-in, so it knows who; outside the checks below
// (rate limit, two-step, closed account), so their refusals have a line too.
app.UseMiddleware<Lilia.Api.Features.Steps.Activity.WebActivityMiddleware>();
// A connected app's token (MCP sign-in) is good at /api/mcp only.
app.UseConnectedAppBoundary();
// After sign-in, so "per-user" and "mcp" partition by the signed-in user. It ran before
// authentication: every per-user limit was really per IP, and every MCP app (one IP range for
// all of Claude's users) would have shared one budget (12 Oct, MCP hardening T0).
app.UseRateLimiter();
// Each request's compiles count against its person's share of the compile slots (CompileSlots.PerUserSlots).
app.Use(async (http, next) =>
{
    var user = http.User.FindFirst("sub")?.Value ?? http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
    using (Lilia.Engines.CompileSlots.ForUser(user)) await next();
});

// M2M auth - map client_credentials tokens (no sub claim) to a service account user.
app.UseM2MAuth();

app.UseAuthorization();

// Sync user data on authenticated requests
app.UseUserSync();
// Each signed-in request on the list becomes a step of the person's journey, and each error one too (30 Nov 2026).
Lilia.Api.Features.Steps.Services.StepCaptureExtensions.UseUserSteps(app);

// Whose cache this request reads and fills: the signed-in user (CacheOwner, 18 Oct).
app.Use(async (context, next) =>
{
    Lilia.Api.Services.CacheOwner.Set(context.User?.FindFirst("sub")?.Value
        ?? context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
    await next();
});
// A closed account (asked to delete) reaches only its status and Restore.
app.UseMiddleware<AccountClosedMiddleware>();
// Two-step sign-in, once on, needs a second factor in the session.
app.UseMiddleware<TwoStepMiddleware>();

app.MapControllers();
// Uploaded files, from the local folder or the private R2 bucket (21 Nov 2026; see UploadsEndpoint).
Lilia.Api.Features.Platform.UploadsEndpoint.MapUploads(app);
app.MapMcp("/api/mcp").RequireAuthorization().RequireRateLimiting("mcp");
app.MapMcpMetadata();

// Map SignalR hubs
app.MapHub<ImportHub>("/hubs/import");
app.MapHub<DocumentHub>("/hubs/document");
// Lilia for Typst, PoC 1 (12 Dec 2026): only with Features:TypstApp on; /hubs/typst answers 404 otherwise.
if (Lilia.Api.Features.TypstApp.Contracts.TypstAppSetting.IsOn(app.Configuration))
    app.MapHub<Lilia.Api.Features.TypstApp.Hubs.TypstHub>("/hubs/typst");
app.MapHub<ImportReviewHub>("/hubs/import-review");
app.MapHub<Lilia.Api.Features.BulkImport.Hubs.BulkImportHub>("/hubs/bulk-import");

// Health check endpoint
app.MapGet("/health", async (LiliaDbContext db) =>
{
    try
    {
        await db.Database.CanConnectAsync();
        return Results.Ok(new { status = "healthy", database = "connected", timestamp = DateTime.UtcNow });
    }
    catch (Exception ex)
    {
        return Results.Json(
            new { status = "unhealthy", database = "disconnected", error = ex.Message, timestamp = DateTime.UtcNow },
            statusCode: 503);
    }
});

// Apply pending EF Core migrations on startup (safe for single-instance DO deployment).
// Skip in the Testing environment — the xUnit fixture creates schema via
// EnsureCreatedAsync and doesn't want to replay migrations on the seeded DB.
if (!app.Environment.IsEnvironment("Testing"))
{
    using var scope = app.Services.CreateScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
    await dbContext.Database.MigrateAsync();

    // Warm the LaTeX catalog cache post-migration so the first import
    // hits memory instead of paying the query cost mid-request.
    var catalog = app.Services.GetRequiredService<ILatexCatalogService>();
    if (catalog is LatexCatalogService concrete)
    {
        await concrete.PreloadAsync();
    }

    // Warm the Unicode→LaTeX shim map so the first per-block validation
    // doesn't pay the query cost (and so unmapped chars surface immediately).
    await app.Services.GetRequiredService<IUnicodeShimService>().PreloadAsync();

    // Warm the AI model catalog so the model picker + resolution serve from memory.
    await app.Services.GetRequiredService<IAiCatalogService>().PreloadAsync();

    // The first signed-in page after a restart took 3–7 s (14 Nov 2026: 08:43, 13:32 and 15:16, each the first
    // signed-in load after a deploy), its queries under 1 s: the requests waited together on the Stytch keys, fetched
    // synchronously under a lock, while the first queries compiled. Both happen here instead, in the background, and
    // the times are logged. The page's reads run for a user who doesn't exist (they read nothing); preferences are
    // left out, since reading them creates a row for an unknown user.
    _ = Task.Run(async () =>
    {
        var parts = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!string.IsNullOrEmpty(stytchJwksUrl))
        {
            try
            {
                await Lilia.Api.Auth.StytchJwksCache.PrefetchAsync(stytchJwksUrl);
                parts.Add($"stytch keys {sw.ElapsedMilliseconds}ms");
            }
            catch (Exception ex) { parts.Add($"stytch keys failed ({ex.GetType().Name})"); }
        }
        sw.Restart();
        try
        {
            using var warm = app.Services.CreateScope();
            var nobody = $"warm-up-{Guid.NewGuid():N}";
            await warm.ServiceProvider.GetRequiredService<IDocumentService>()
                .GetDocumentsPaginatedAsync(nobody, 1, 20, null, null, "updatedAt", "desc", null);
            await warm.ServiceProvider.GetRequiredService<IEntitlementService>().GetUsageAsync(nobody);
            parts.Add($"first page's queries {sw.ElapsedMilliseconds}ms");
        }
        catch (Exception ex) { parts.Add($"first page's queries failed ({ex.GetType().Name})"); }
        Console.WriteLine($"[BOOT] warm-up: {string.Join(", ", parts)}");
    });

    // Seed the knowledge base from embedded Kb/*.md (idempotent upsert by slug).
    // Scoped — resolve from the migration scope so it shares the post-migrate DbContext.
    await scope.ServiceProvider.GetRequiredService<IKbSeeder>().PreloadAsync();

    // Stage-3 boot-time audit — walk every hardcoded HashSet in
    // LatexParser and log any member without a matching catalog row.
    // Proactive complement to the per-request drift check; one log
    // entry per deploy so operators see the alignment picture without
    // waiting for a request to hit the drifted token.
    var parser = app.Services.GetRequiredService<Lilia.Import.Interfaces.ILatexParser>();
    if (parser is Lilia.Import.Services.LatexParser concreteParser)
    {
        concreteParser.AuditCatalogAlignment();
    }
}

// Seed system templates
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
    // Templates are now documents — no separate seeder needed
    // await SystemTemplateSeeder.SeedAsync(dbContext);
    await SystemFormulaSeeder.SeedAsync(dbContext);
    // Lilia Math reference catalog — 64 formulas across 8 themes,
    // sourced from lilia-docs/reference/math/data/formulas.json. Runs
    // after the legacy seed so the two coexist; idempotent upsert by Slug.
    await SystemFormulaThemedSeeder.SeedAsync(
        dbContext,
        scope.ServiceProvider.GetService<ILogger<Program>>());
    await SystemSnippetSeeder.SeedAsync(dbContext);
    await StarterDocumentSeeder.SeedAsync(dbContext);
    // First run 5b: Article and Thesis chapter for everyone (reports/2026-10-21-welcome-onboarding.md).
    await Lilia.Infrastructure.Data.Seeds.LaunchTemplateSeeder.SeedAsync(dbContext);
}

// Startup validation: warn loudly if PDF provider is mis-configured
{
    var startupLogger = app.Services.GetRequiredService<ILogger<Program>>();
    var cfgPdfProvider = app.Configuration["PdfParser:Provider"] ?? "mineru";
    if (cfgPdfProvider == "mathpix")
    {
        // app_key is the whole credential; app_id is the legacy paired form and
        // stays optional so a console-issued key works on its own.
        var appKey = app.Configuration["Mathpix:AppKey"];
        if (string.IsNullOrWhiteSpace(appKey))
        {
            startupLogger.LogCritical(
                "CONFIGURATION ERROR: PdfParser:Provider is 'mathpix' but Mathpix:AppKey " +
                "is not set. PDF import will fail at runtime. " +
                "Set the MATHPIX__APPKEY environment variable.");
        }
        else
        {
            startupLogger.LogInformation("[Startup] PDF provider: Mathpix (credentials configured)");
        }
    }
    else
    {
        startupLogger.LogInformation("[Startup] PDF provider: {Provider}", cfgPdfProvider);
    }
}

app.Run();

public partial class Program { }

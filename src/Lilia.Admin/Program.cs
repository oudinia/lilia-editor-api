using Lilia.Admin.Components;
using Lilia.Admin.Data;
using Lilia.Admin.Security;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

// The admin and support console (16 Oct 2026): what happens in Lilia, for the operator. Its own
// process on 127.0.0.1, reached at admin.liliaeditor.com through the tunnel, behind Cloudflare
// Access; it reads the API's database. See Security/AdminAccess for who may open it.
var builder = WebApplication.CreateBuilder(args);

// The API's user secrets hold the connection strings; load them in every environment, like the API.
builder.Configuration.AddUserSecrets<Program>(optional: true);
// 2 Dec 2026: production's settings come from Doppler (lilia/prd) as environment variables
// (ops/restart-admin.sh); added after the user secrets, so they win over them. Without Doppler the
// environment doesn't carry the connection, and the user secrets are used as before.
builder.Configuration.AddEnvironmentVariables();

var database = DatabaseTarget.Resolve(builder.Configuration);
Console.WriteLine($"[BOOT] admin database target: {database}");
// A handful of connections: the console is one operator, and Neon's pool is shared with the API.
var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { MaxPoolSize = 5, ApplicationName = "lilia-admin" };
builder.Services.AddDbContextFactory<LiliaDbContext>(o => o
    .UseNpgsql(connection.ConnectionString)
    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));
// Data protection (Blazor's antiforgery tokens and circuit state) with its key ring in the database, shared with the
// API and with a standby machine (21 Nov 2026; LiliaDataProtection). AddDbContextFactory also registers the scoped
// context the key store reads through.
builder.Services.AddLiliaDataProtection();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<AdminQueries>();
builder.Services.AddScoped<AdminStats>();
builder.Services.AddScoped<AdminDocuments>();
builder.Services.AddScoped<AdminActions>();
builder.Services.AddScoped<AdminPromotions>();
builder.Services.AddScoped<AdminOperations>();
builder.Services.AddScoped<AdminCredits>();
builder.Services.AddScoped<AdminJourneys>();
builder.Services.AddScoped<AdminSpend>();
builder.Services.AddScoped<AdminConnector>();
builder.Services.AddScoped<AdminWatchlist>();
// Import reviews (2 Dec 2026): read-only from the local SQLite file ops/import-review.py writes (ImportReviews:DbPath).
builder.Services.AddScoped<ImportReviews>();
// Emails sent (3 Dec 2026): read-only from email_log, which the API's email gateway writes.
builder.Services.AddScoped<AdminEmails>();
builder.Services.AddScoped<AdminActivity>();
// The actions people took, one per [Activity] line (14 Dec 2026, activity_events).
builder.Services.AddScoped<AdminActivityLog>();
builder.Services.AddScoped<AdminPulse>();
// Usage (11 Dec 2026): how many accounts really use Lilia, and how much of each allowance they use.
builder.Services.AddScoped<AdminUsage>();
builder.Services.AddScoped<AdminAskInsights>();
// Document structure (3 Dec 2026): each document's block types, counts, settings and red flags; never its text or title.
builder.Services.AddScoped<AdminDocumentStructure>();

builder.AddAdminAccess();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

/// <summary>For WebApplicationFactory in the tests.</summary>
public partial class Program;

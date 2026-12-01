using System.Diagnostics;
using System.Security.Claims;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lilia.Api.Filters;

/// <summary>
/// The editor's quick AI actions (generate a block, revise a block or table, improve text, suggest an
/// equation, the grammar and citation checks, an abstract) spend from the author's Ask Lilia allowance and
/// the site's AI budget, like Ask Lilia itself (4 Nov 2026). Before, they were neither checked nor
/// counted: a launch on a fixed, prepaid AI budget had a door left open. Checked before the action (402
/// when there's no room, through <see cref="ExceptionLoggingFilter"/>), and debited after it with what
/// the request's model calls used (<see cref="IAiService.Spent"/>).
///
/// <para>1 Dec 2026 (the owner: "everything charged to our Anthropic API key must be measured, from every path"): these
/// actions debited credits but wrote no <c>ai_requests</c> row, so their model, tokens and cost on our key were nowhere.
/// Each request that called the model now writes one, with the cost at list prices, before the debit (which it links
/// to). Credits charged are unchanged. <see cref="AiRequest.Skill"/> says which action (<c>editor:improve-text</c>).</para>
/// </summary>
public sealed class MeteredAiAttribute : TypeFilterAttribute
{
    public MeteredAiAttribute() : base(typeof(MeteredAiFilter)) { }

    /// <summary>The closest <c>ai_requests.purpose</c> (CHECK-constrained) and the label kept in its skill column, by action.</summary>
    internal static (string Purpose, string Skill) Describe(string? action) => action switch
    {
        "GenerateBlock" => ("other", "editor:generate-block"),
        "ReviseBlock" => ("rephrase", "editor:revise-block"),
        "ImproveText" => ("rephrase", "editor:improve-text"),
        "SuggestEquation" => ("other", "editor:suggest-equation"),
        "GrammarCheck" => ("rephrase", "editor:grammar-check"),
        "CitationCheck" => ("suggest_bibliography", "editor:citation-check"),
        "GenerateAbstract" => ("summarise", "editor:abstract"),
        "GenerateSummary" => ("summarise", "editor:document-summary"),
        _ => ("other", "editor:" + (action ?? "action").ToLowerInvariant()),
    };

    private sealed class MeteredAiFilter(
        IEntitlementService entitlements, IAiService ai, IServiceScopeFactory scopes, IConfiguration configuration, ILogger<MeteredAiFilter> logger)
        : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var user = context.HttpContext.User;
            var userId = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (userId is null)
            {
                await next();
                return;
            }

            try
            {
                await entitlements.EnsureQuotaAsync(userId, QuotaResource.AiCredits, delta: 1, context.HttpContext.RequestAborted);
            }
            catch (QuotaExceededException ex) when (ex.Resource == "aiCreditsPerMonth" && !configuration.GetValue("AI:EnforceCredits", false))
            {
                // Allowances only log until AI:EnforceCredits; the site's budget always holds (it rethrows).
                logger.LogInformation("[Ai] User {UserId} over the allowance; credit enforcement off — allowing", userId);
            }

            var sw = Stopwatch.StartNew();
            var executed = await next();

            var (model, use) = ai.Spent;
            if (model is null || use.Input + use.Output == 0) return;
            var requestId = await RecordRequestAsync(context, executed, userId, model, use, (int)sw.ElapsedMilliseconds);
            try
            {
                // Not the request's token: an author who closes the page has still spent it.
                await entitlements.RecordAiSpendAsync(userId, model, use, requestId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Ai] Could not record {Model} spend for user {UserId}", model, userId);
            }
        }

        /// <summary>The audit row for what the action's model calls used; null if it could not be written (logged).</summary>
        private async Task<Guid?> RecordRequestAsync(ActionExecutingContext context, ActionExecutedContext executed, string userId,
            string model, AiTokenUse use, int latencyMs)
        {
            try
            {
                var action = (context.ActionDescriptor as ControllerActionDescriptor)?.ActionName;
                var (purpose, skill) = Describe(action);
                // The document summary names its document in the route; the other actions carry text, not a document.
                Guid? documentId = action == "GenerateSummary" && context.RouteData.Values.TryGetValue("id", out var raw)
                    && Guid.TryParse(raw?.ToString(), out var id) ? id : null;
                var failed = executed.Exception is not null && !executed.ExceptionHandled;
                var row = new AiRequest
                {
                    Id = Guid.NewGuid(), UserId = userId, DocumentId = documentId, Purpose = purpose, Skill = skill,
                    Provider = "anthropic", Model = model.Length > 60 ? model[..60] : model, PromptHash = string.Empty,
                    PromptTokens = use.Input, CompletionTokens = use.Output, CacheReadTokens = use.CacheRead, CacheWriteTokens = use.CacheWrite,
                    LargestPromptTokens = use.Input, CostUsd = AiArchitectPricing.ComputeCostUsd(model, use),
                    Status = failed ? "error" : "success",
                    ErrorMessage = failed ? Truncate(executed.Exception!.Message, 500) : null,
                    LatencyMs = latencyMs, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
                };
                // Its own context: the action's may hold changes of its own, which this must neither save nor trip on.
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
                db.AiRequests.Add(row);
                await db.SaveChangesAsync(CancellationToken.None);
                return row.Id;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Ai] Could not write the ai_requests row for {Model} spend by user {UserId}", model, userId);
                return null;
            }
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
    }
}

using Lilia.Api.Services;
using Lilia.Api.Services.Email;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.Onboarding;

/// <summary>What the web needs to run the first run, the tour and the first wins.</summary>
public sealed record OnboardingDto(
    DateTime CreatedAt,
    bool Verified,
    bool WelcomeSent,
    DateTime? FirstDocumentAt,
    string? FirstDocumentRoute,
    int? TourStepReached,
    bool TourSeen,
    DateTime? FirstValidatePassAt,
    DateTime? FirstExportAt,
    bool TipsOptOut,
    bool Legacy,
    /// <summary>This call recorded the step for the first time: show its first-win line.</summary>
    bool JustRecorded = false);

/// <summary>Body of POST /api/me/onboarding/{step}; each step reads what it needs.</summary>
public sealed record OnboardingStepRequest(string? Route = null, int? Step = null, bool? OptOut = null,
    string? Name = null, string? TimeZone = null,
    // "verified": the one-time code of the emailed link just used (EmailProof).
    string? Proof = null);

public interface IOnboardingService
{
    /// <summary>The person's onboarding row, created on first need. <paramref name="newAccount"/>: from the sign-up itself.</summary>
    Task<UserOnboarding?> EnsureAsync(string userId, bool newAccount = false, CancellationToken ct = default);
    Task<OnboardingDto?> GetAsync(string userId, CancellationToken ct = default);
    /// <summary>Records one of <see cref="OnboardingSteps.All"/>; null when the step or the user is unknown.</summary>
    Task<OnboardingDto?> RecordAsync(string userId, string step, OnboardingStepRequest? request, CancellationToken ct = default);
    /// <summary>
    /// Marks the address confirmed when it is known to be real, and sends the welcome email once it has been confirmed
    /// for <see cref="OnboardingService.WelcomeDelaySetting"/> (90 s); at most once per account. False when not sent (yet).
    /// </summary>
    Task<bool> TrySendWelcomeAsync(string userId, CancellationToken ct = default);
    /// <summary>Sends every welcome now due (confirmed long enough ago, never sent); returns how many went out.</summary>
    Task<int> SendDueWelcomesAsync(CancellationToken ct = default);
    /// <summary>
    /// For a new account whose address Stytch hasn't confirmed: Lilia's "Confirm your email", in the
    /// account's language, under the per-address limit (so a sign-up page that also asks sends one).
    /// </summary>
    Task<bool> TrySendConfirmationAsync(string userId, CancellationToken ct = default);
    /// <summary>Keeps <c>User.Locale</c> on the interface language (en, fr, es) the person uses.</summary>
    Task SetLocaleAsync(string userId, string? locale, CancellationToken ct = default);
}

public static class OnboardingSteps
{
    public const string Start = "start";
    public const string Verified = "verified";
    public const string FirstDocument = "first-document";
    public const string TourStep = "tour-step";
    public const string TourSeen = "tour-seen";
    public const string TourRestart = "tour-restart";
    public const string FirstValidatePass = "first-validate-pass";
    public const string FirstExport = "first-export";
    public const string TipsOptOut = "tips-opt-out";

    public static readonly string[] All =
        [Start, Verified, FirstDocument, TourStep, TourSeen, TourRestart, FirstValidatePass, FirstExport, TipsOptOut];

    public static readonly string[] Routes = ["blank", "template", "import", "describe", "shared"];

    /// <summary>
    /// Accounts created before this (21 Oct 2026, midnight in Paris) have no welcome, no follow-up and
    /// no forced tour.
    /// </summary>
    public static readonly DateTime LaunchedAt = new(2026, 10, 20, 22, 0, 0, DateTimeKind.Utc);
}

/// <summary>
/// The server side of the welcome and onboarding process (reports/2026-10-21-welcome-onboarding.md):
/// one <see cref="UserOnboarding"/> row per account, timestamps only, never content.
/// </summary>
public sealed class OnboardingService(
    LiliaDbContext db,
    IEmailService email,
    ILogger<OnboardingService> logger,
    IStytchUserLookup? stytch = null,
    Microsoft.Extensions.Caching.Distributed.IDistributedCache? cache = null,
    EmailSettings? emailSettings = null,
    Lilia.Api.Features.Steps.Contracts.IUserSteps? steps = null,
    IConfiguration? config = null) : IOnboardingService
{
    /// <summary>
    /// How long after the address is confirmed the welcome waits, in seconds (2 Dec 2026). The welcome chooses its
    /// variant from what the person did by then: an email sign-up through Claude confirmed at 17:16:25 and connected at
    /// 17:16:50, but got the usual welcome at 17:16:25 (launch check of API #730). 0 sends at confirmation.
    /// </summary>
    public const string WelcomeDelaySetting = "Onboarding:WelcomeDelaySeconds";
    public const int DefaultWelcomeDelaySeconds = 90;
    /// <summary>The sweep never reaches past this: an old account whose welcome failed long ago gets none now.</summary>
    public static readonly TimeSpan WelcomeSweepWindow = TimeSpan.FromDays(2);
    public const int MaxWelcomesPerSweep = 100;

    private TimeSpan WelcomeDelay =>
        TimeSpan.FromSeconds(Math.Max(0, config?.GetValue(WelcomeDelaySetting, DefaultWelcomeDelaySeconds) ?? DefaultWelcomeDelaySeconds));

    /// <summary>
    /// The browser can't be relied on to ask for it: a returning browser runs its cached copy of the
    /// app for a few seconds after a deploy (21 Oct, the owner's own sign-up). So the server does.
    /// </summary>
    public async Task<bool> TrySendConfirmationAsync(string userId, CancellationToken ct = default)
    {
        if (stytch is not { CanAsk: true } || !userId.StartsWith("user-", StringComparison.Ordinal)) return false;
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || string.IsNullOrWhiteSpace(user.Email) || StytchUserLookup.IsPlaceholder(user.Email)) return false;
        var info = await stytch.FindAsync(userId, ct);
        if (info is null || info.EmailVerified) return false;
        if (!await Lilia.Api.Services.Email.AuthEmailLimit.TryTakeAsync(cache, user.Email, ct)) return false;
        var token = await stytch.MintMagicLinkAsync(userId, 7 * 24 * 60, ct);
        if (token is null) return false;
        var origin = (emailSettings?.BaseUrl ?? "https://editor.liliaeditor.com").TrimEnd('/');
        var proof = await Lilia.Api.Services.Email.EmailProof.IssueAsync(cache, userId, 7 * 24 * 60, ct);
        var url = $"{origin}/auth/callback?stytch_token_type=magic_links&token={Uri.EscapeDataString(token)}&intent=verify"
            + Lilia.Api.Services.Email.EmailProof.Query(proof);
        await email.SendStytchVerificationAsync(user.Email, url, user.Locale);
        logger.LogInformation("[Onboarding] confirmation email sent to {UserId} ({Locale})", userId, EmailTemplates.Language(user.Locale));
        return true;
    }

    // One request at a time creates a person's onboarding row (30 Nov 2026). A new account's first page asks for it
    // from two or three requests at once; the losers' insert failed on PK_user_onboarding, which was caught, but each
    // sign-up left a database error in the log. The others now wait and find the row.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> EnsureGates = new();

    public async Task<UserOnboarding?> EnsureAsync(string userId, bool newAccount = false, CancellationToken ct = default)
    {
        var row = await db.UserOnboarding.FirstOrDefaultAsync(o => o.UserId == userId, ct);
        if (row is not null) return row;
        var gate = EnsureGates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await CreateIfMissingAsync(userId, newAccount, ct);
        }
        finally
        {
            gate.Release();
            if (gate.CurrentCount == 1) EnsureGates.TryRemove(new KeyValuePair<string, SemaphoreSlim>(userId, gate));
        }
    }

    private async Task<UserOnboarding?> CreateIfMissingAsync(string userId, bool newAccount, CancellationToken ct)
    {
        var row = await db.UserOnboarding.FirstOrDefaultAsync(o => o.UserId == userId, ct);
        if (row is not null) return row;
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return null;

        row = new UserOnboarding { UserId = userId, CreatedAt = user.CreatedAt };
        if (!newAccount && user.CreatedAt < OnboardingSteps.LaunchedAt)
        {
            // An account from before onboarding existed: it never gets the welcome or the
            // follow-up, and the tour waits for Help → Take the tour.
            row.WelcomeSentAt = row.FollowUpSentAt = row.TourSeenAt = DateTime.UtcNow;
            row.VerifiedAt = user.CreatedAt;
        }
        db.UserOnboarding.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two first requests at once: the other one created it.
            db.Entry(row).State = EntityState.Detached;
            row = await db.UserOnboarding.FirstOrDefaultAsync(o => o.UserId == userId, ct);
        }
        return row;
    }

    public async Task<OnboardingDto?> GetAsync(string userId, CancellationToken ct = default)
    {
        var row = await EnsureAsync(userId, ct: ct);
        if (row is null) return null;
        if (row.WelcomeSentAt is null && await TrySendWelcomeAsync(userId, ct))
            await db.Entry(row).ReloadAsync(ct);
        return ToDto(row);
    }

    public async Task<OnboardingDto?> RecordAsync(string userId, string step, OnboardingStepRequest? request, CancellationToken ct = default)
    {
        if (!OnboardingSteps.All.Contains(step)) return null;
        var row = await EnsureAsync(userId, ct: ct);
        if (row is null) return null;
        var now = DateTime.UtcNow;
        var first = false;

        switch (step)
        {
            case OnboardingSteps.Start:
                // From the web right after sign-up: the name typed there, and the browser's time zone.
                if (!string.IsNullOrWhiteSpace(request?.TimeZone) && request.TimeZone.Length <= 64)
                    row.TimeZone ??= request.TimeZone.Trim();
                if (!string.IsNullOrWhiteSpace(request?.Name))
                {
                    var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
                    if (string.IsNullOrWhiteSpace(user.Name))
                        user.Name = request.Name.Trim()[..Math.Min(request.Name.Trim().Length, 120)];
                }
                break;
            case OnboardingSteps.Verified:
                // The code of the emailed link proves the address; Stytch never says so for Lilia's links
                // (EmailProof, 8 Nov 2026). Without it, the welcome still asks Stytch, as before.
                if (row.VerifiedAt is null && await Lilia.Api.Services.Email.EmailProof.RedeemAsync(cache, userId, request?.Proof, ct))
                {
                    row.VerifiedAt = now;
                    logger.LogInformation("[Onboarding] {UserId} confirmed the address with an emailed link", userId);
                    steps?.Record(new Lilia.Api.Features.Steps.Contracts.StepEntry(userId, Lilia.Api.Features.Steps.Contracts.StepKinds.EmailConfirmed, Detail: "emailed link"));
                }
                await db.SaveChangesAsync(ct);
                await TrySendWelcomeAsync(userId, ct);
                await db.Entry(row).ReloadAsync(ct);
                return ToDto(row);
            case OnboardingSteps.FirstDocument:
                if (row.FirstDocumentAt is null)
                {
                    row.FirstDocumentAt = now;
                    var route = request?.Route?.Trim().ToLowerInvariant();
                    row.FirstDocumentRoute = route is not null && OnboardingSteps.Routes.Contains(route) ? route : null;
                    first = true;
                }
                break;
            case OnboardingSteps.TourStep:
                if (request?.Step is >= 1 and <= 4 && request.Step > (row.TourStepReached ?? 0))
                    row.TourStepReached = request.Step;
                break;
            case OnboardingSteps.TourSeen:
                if (row.TourSeenAt is null) { row.TourSeenAt = now; first = true; }
                break;
            case OnboardingSteps.TourRestart:
                // Help → Take the tour: counted; TourSeenAt stays, so it never comes back on its own.
                row.TourRestarts++;
                break;
            case OnboardingSteps.FirstValidatePass:
                if (row.FirstValidatePassAt is null) { row.FirstValidatePassAt = now; first = true; }
                break;
            case OnboardingSteps.FirstExport:
                if (row.FirstExportAt is null) { row.FirstExportAt = now; first = true; }
                break;
            case OnboardingSteps.TipsOptOut:
                row.TipsOptOut = request?.OptOut ?? true;
                break;
        }
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return ToDto(row) with { JustRecorded = first };
    }

    public async Task<bool> TrySendWelcomeAsync(string userId, CancellationToken ct = default)
    {
        var row = await EnsureAsync(userId, ct: ct);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null || user is null || row.WelcomeSentAt is not null) return false;
        if (string.IsNullOrWhiteSpace(user.Email) || StytchUserLookup.IsPlaceholder(user.Email)
            || user.DeletionRequestedAt is not null || user.Banned)
            return false;

        if (row.VerifiedAt is null)
        {
            // Stytch says whether the address is verified (Google sign-ups always are). Without a
            // Stytch secret (dev, tests) every address counts as real.
            if (stytch is { CanAsk: true } && userId.StartsWith("user-", StringComparison.Ordinal))
            {
                var info = await stytch.FindAsync(userId, ct);
                if (info is not { EmailVerified: true }) return false;
            }
            var verified = await db.UserOnboarding.Where(o => o.UserId == userId && o.VerifiedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.VerifiedAt, DateTime.UtcNow), ct);
            // Stytch says so (a Google sign-up), or no Stytch to ask: the address counts as confirmed now.
            if (verified > 0)
                steps?.Record(new Lilia.Api.Features.Steps.Contracts.StepEntry(userId, Lilia.Api.Features.Steps.Contracts.StepKinds.EmailConfirmed,
                    Detail: stytch is { CanAsk: true } ? "sign-in provider" : "no check"));
        }

        // Decided later (2 Dec 2026): the welcome goes WelcomeDelay after the confirmation, from the sweep
        // (WelcomeBackgroundService) or from whichever call comes after that, so it can see an app connecting meanwhile.
        var dueBy = DateTime.UtcNow - WelcomeDelay;
        var due = await db.UserOnboarding.AsNoTracking()
            .AnyAsync(o => o.UserId == userId && o.VerifiedAt != null && o.VerifiedAt <= dueBy, ct);
        if (!due) return false;

        // Claim the send first, so two requests at once can't both send it.
        var claimed = await db.UserOnboarding.Where(o => o.UserId == userId && o.WelcomeSentAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.WelcomeSentAt, DateTime.UtcNow), ct);
        if (claimed == 0) return false;
        try
        {
            var fromConnector = await CameThroughConnectorAsync(userId, ct);
            await email.SendWelcomeAsync(user.Email, user.Name, user.Locale, fromConnector);
            logger.LogInformation("[Onboarding] welcome email sent to {UserId} ({Locale}{Variant})", userId, EmailTemplates.Language(user.Locale),
                fromConnector ? ", connector" : "");
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Onboarding] welcome email to {UserId} failed; it will be tried again", userId);
            await db.UserOnboarding.Where(o => o.UserId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.WelcomeSentAt, (DateTime?)null), ct);
            return false;
        }
    }

    public async Task<int> SendDueWelcomesAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var dueBy = now - WelcomeDelay;
        var oldest = now - WelcomeSweepWindow;
        var due = await db.UserOnboarding.AsNoTracking()
            .Where(o => o.WelcomeSentAt == null && o.VerifiedAt != null && o.VerifiedAt <= dueBy && o.VerifiedAt >= oldest
                && o.CreatedAt >= OnboardingSteps.LaunchedAt)
            .OrderBy(o => o.VerifiedAt).Select(o => o.UserId).Take(MaxWelcomesPerSweep).ToListAsync(ct);
        var sent = 0;
        foreach (var id in due)
        {
            if (await TrySendWelcomeAsync(id, ct)) sent++;
        }
        return sent;
    }

    /// <summary>
    /// The account began in, or went on to, an AI app's connector (1 Dec 2026, the owner: people who signed up through the
    /// connector connected Claude and never asked it anything): its entry page was <c>/oauth/authorize</c>, or it has a
    /// connector step (connected, tools listed, a call) or any step from the connector. Their welcome gives three requests
    /// to try in that app instead of "Open Lilia".
    /// </summary>
    private async Task<bool> CameThroughConnectorAsync(string userId, CancellationToken ct)
    {
        try
        {
            return await db.UserSteps.AsNoTracking().AnyAsync(s => s.UserId == userId
                && ((s.Kind == Lilia.Api.Features.Steps.Contracts.StepKinds.Entry && s.Route != null && s.Route.StartsWith(ConnectorEntryRoute))
                    || s.Kind.StartsWith(ConnectorKindPrefix)
                    || s.Source == Lilia.Api.Features.Steps.Contracts.StepSources.Connector), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never worth a missing welcome: the usual one goes.
            logger.LogWarning(ex, "[Onboarding] could not read {UserId}'s entry steps; the usual welcome goes", userId);
            return false;
        }
    }

    /// <summary>The consent page an AI app sends a person to (the entry path is kept without its query).</summary>
    internal const string ConnectorEntryRoute = "/oauth/authorize";
    /// <summary>connector.connected, connector.call, connector.tools_listed, connector.prompts_listed…</summary>
    internal const string ConnectorKindPrefix = "connector.";

    public async Task SetLocaleAsync(string userId, string? locale, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(locale)) return;
        var lang = EmailTemplates.Language(locale);
        // Only the three interface languages are kept; "de-DE" from a browser says nothing about them.
        if (!locale.Trim().StartsWith(lang, StringComparison.OrdinalIgnoreCase)) return;
        await db.Users.Where(u => u.Id == userId && (u.Locale == null || u.Locale != lang))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Locale, lang), ct);
    }

    private static OnboardingDto ToDto(UserOnboarding o) => new(
        o.CreatedAt, o.VerifiedAt is not null, o.WelcomeSentAt is not null, o.FirstDocumentAt, o.FirstDocumentRoute,
        o.TourStepReached, o.TourSeenAt is not null, o.FirstValidatePassAt, o.FirstExportAt, o.TipsOptOut,
        Legacy: o.CreatedAt < OnboardingSteps.LaunchedAt);
}

/// <summary>
/// Sends the welcomes that are due (2 Dec 2026): every 30 seconds, each account confirmed more than
/// <see cref="OnboardingService.WelcomeDelaySetting"/> ago whose welcome hasn't gone. It reads the database, so a restart
/// loses no pending welcome. Off under tests unless <c>Onboarding:WelcomeSweep:Enabled</c> says so.
/// </summary>
public sealed class WelcomeBackgroundService(IServiceScopeFactory scopes, ILogger<WelcomeBackgroundService> logger) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        using var timer = new PeriodicTimer(Every);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var sent = await scope.ServiceProvider.GetRequiredService<IOnboardingService>().SendDueWelcomesAsync(stoppingToken);
                if (sent > 0) logger.LogInformation("[Onboarding] {Count} welcome email(s) sent by the sweep", sent);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "[Onboarding] welcome sweep failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

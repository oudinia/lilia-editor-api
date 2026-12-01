using Lilia.Api.Events.Common;

namespace Lilia.Api.Features.Onboarding;

/// <summary>
/// Wolverine handler for <see cref="UserCreatedEvent"/>: opens the person's onboarding record and
/// sends the welcome email when the address is already known to be real (a Google sign-up). An
/// email-and-password sign-up gets Lilia's confirmation email now, and the welcome once they confirm.
/// </summary>
public class WelcomeOnSignUpHandler
{
    /// <summary>
    /// How long a confirmed new account's welcome waits (1 Dec 2026). The account is created by the browser's first
    /// signed-in request, and the page it came in on (<c>/oauth/authorize</c> for someone an AI app sent) arrives at the
    /// same moment and is written about 2 s later; the welcome reads it to choose the connector variant. 0 sends at once.
    /// </summary>
    public const string WaitSetting = "Onboarding:WelcomeWaitMs";
    public const int DefaultWaitMs = 5000;

    public async Task Handle(UserCreatedEvent evt, IOnboardingService onboarding, IConfiguration config, CancellationToken ct)
    {
        await onboarding.EnsureAsync(evt.UserId, newAccount: true, ct);
        // An unconfirmed address gets Lilia's confirmation (the welcome follows the click); a confirmed one (Google), the
        // welcome, once the entry page has had time to be written.
        if (await onboarding.TrySendConfirmationAsync(evt.UserId, ct)) return;
        var wait = config.GetValue(WaitSetting, DefaultWaitMs);
        if (wait > 0) await Task.Delay(wait, ct);
        await onboarding.TrySendWelcomeAsync(evt.UserId, ct);
    }
}

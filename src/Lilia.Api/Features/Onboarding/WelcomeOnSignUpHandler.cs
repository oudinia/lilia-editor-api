using Lilia.Api.Events.Common;

namespace Lilia.Api.Features.Onboarding;

/// <summary>
/// Wolverine handler for <see cref="UserCreatedEvent"/>: opens the person's onboarding record and sends Lilia's
/// confirmation email to an address not yet confirmed. A confirmed one (a Google sign-up) is marked so now; its welcome
/// follows 90 s later from the sweep (<see cref="WelcomeBackgroundService"/>), as every welcome does since 2 Dec 2026.
/// </summary>
public class WelcomeOnSignUpHandler
{
    public async Task Handle(UserCreatedEvent evt, IOnboardingService onboarding, CancellationToken ct)
    {
        await onboarding.EnsureAsync(evt.UserId, newAccount: true, ct);
        if (await onboarding.TrySendConfirmationAsync(evt.UserId, ct)) return;
        // Marks a confirmed address; sends only when the welcome delay is 0.
        await onboarding.TrySendWelcomeAsync(evt.UserId, ct);
    }
}

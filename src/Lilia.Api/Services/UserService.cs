using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Services;

public class UserService : IUserService
{
    private readonly LiliaDbContext _context;
    private readonly IDocumentService _documentService;
    private readonly ILogger<UserService> _logger;

    // Sharing's part at sign-up: invitations sent to this address become shares (2 Nov 2026, step 3).
    private readonly Lilia.Api.Directories.ISharingAccounts? _sharingAccounts;
    private readonly Wolverine.IMessageBus? _bus;
    // The account's first step of its journey (30 Nov 2026, Features/Steps).
    private readonly Lilia.Api.Features.Steps.Contracts.IUserSteps? _steps;

    public UserService(LiliaDbContext context, IDocumentService documentService, ILogger<UserService> logger, Lilia.Api.Directories.ISharingAccounts? sharingAccounts = null,
        Wolverine.IMessageBus? bus = null, Lilia.Api.Features.Steps.Contracts.IUserSteps? steps = null)
    {
        _steps = steps;
        _sharingAccounts = sharingAccounts;
        _bus = bus;
        _context = context;
        _documentService = documentService;
        _logger = logger;
    }

    public async Task<UserDto?> GetUserAsync(string userId)
    {
        var user = await _context.Users.FindAsync(userId);
        return user == null ? null : MapToDto(user);
    }

    public async Task<UserDto> CreateOrUpdateUserAsync(CreateOrUpdateUserDto dto)
    {
        // Look up by ID first, but also fall back to email — handles the case
        // where the same human user signs in via two identity providers that
        // mint different `sub` claims for the same email address. Without
        // this, the second sign-in races on `users_email_key` and 500s.
        var user = await _context.Users.FindAsync(dto.Id)
            ?? (string.IsNullOrEmpty(dto.Email)
                ? null
                : await _context.Users.FirstOrDefaultAsync(u => u.Email == dto.Email));
        var isNewUser = user == null;

        if (user == null)
        {
            user = new User
            {
                Id = dto.Id,
                Email = dto.Email,
                Name = dto.Name,
                Image = dto.Image,
                Locale = dto.Locale,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _context.Users.Add(user);

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Race: another request inserted a user with the same id OR
                // the same email between our lookup and SaveChanges. Detach
                // the failed entity and re-fetch by id, then by email.
                _context.Entry(user).State = EntityState.Detached;
                user = await _context.Users.FindAsync(dto.Id);
                if (user == null && !string.IsNullOrEmpty(dto.Email))
                {
                    user = await _context.Users.FirstOrDefaultAsync(u => u.Email == dto.Email);
                }
                if (user != null)
                {
                    user.Email = dto.Email;
                    user.Name = dto.Name;
                    user.Image = dto.Image;
                    user.UpdatedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync();
                    // Race recovered — the row already existed, so skip the
                    // starter-document clone on this request to avoid
                    // duplicating it for the same user.
                    isNewUser = false;
                }
                else
                {
                    // Couldn't recover — re-throw so the caller sees a real
                    // error instead of a silent null.
                    throw;
                }
            }
        }
        else
        {
            user.Email = dto.Email;
            // A token without a name (or picture) keeps the one the author set in Settings → Profile.
            if (!string.IsNullOrWhiteSpace(dto.Name)) user.Name = dto.Name;
            if (!string.IsNullOrWhiteSpace(dto.Image)) user.Image = dto.Image;
            user.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
        }

        if (isNewUser)
        {
            _steps?.Record(new Lilia.Api.Features.Steps.Contracts.StepEntry(user!.Id, Lilia.Api.Features.Steps.Contracts.StepKinds.AccountCreated));
            // A new account, once: its default team, onboarding record and welcome email follow
            // (CreateDefaultTeamHandler, WelcomeOnSignUpHandler). Durable, so a restart doesn't lose it.
            if (_bus is not null)
            {
                try
                {
                    await _bus.PublishAsync(new Events.Common.UserCreatedEvent(user!.Id, user.Email, Lilia.Api.Services.EmailService.FirstName(user.Name)));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[Onboarding] UserCreatedEvent for {UserId} not published", dto.Id);
                }
            }

            // Clone starter documents (never while plan limits are on, as in production).
            try
            {
                var count = await _documentService.CloneStarterDocumentsAsync(dto.Id);
                if (count > 0)
                    _logger.LogInformation("[Onboarding] Cloned {Count} starter documents for new user {UserId}", count, dto.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Onboarding] Failed to clone starter documents for user {UserId}", dto.Id);
            }
        }

        // Accept any pending invites for this email
        if (!string.IsNullOrEmpty(dto.Email))
        {
            if (_sharingAccounts is not null) await _sharingAccounts.ClaimInvitesAsync(dto.Id, dto.Email);
        }

        return MapToDto(user!);
    }

    public async Task<UserDto?> GetUserByEmailAsync(string email)
    {
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == email);
        return user == null ? null : MapToDto(user);
    }

    private static UserDto MapToDto(User u)
    {
        return new UserDto(u.Id, u.Email, u.Name, u.Image, u.CreatedAt);
    }
}

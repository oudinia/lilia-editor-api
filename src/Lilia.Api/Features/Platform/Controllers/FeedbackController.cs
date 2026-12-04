using System.Text.Json;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Lilia.Api.Services;
using Lilia.Core.Interfaces;

namespace Lilia.Api.Features.Platform.Controllers;

[ApiController]
[Route("api/feedback")]
[Authorize]
public class FeedbackController : ControllerBase
{
    private readonly LiliaDbContext _db;
    private readonly ILogger<FeedbackController> _logger;
    private readonly IConfiguration _config;
    private readonly IEmailService _email;
    private readonly IEntitlementService _entitlements;
    private readonly IStorageService _storage;
    private readonly EmailSettings _emailSettings;
    private readonly IDistributedCache? _cache;

    public FeedbackController(LiliaDbContext db, ILogger<FeedbackController> logger, IConfiguration config,
        IEmailService email, IEntitlementService entitlements, IStorageService storage, EmailSettings emailSettings,
        IDistributedCache? cache = null)
    {
        _db = db;
        _logger = logger;
        _config = config;
        _email = email;
        _entitlements = entitlements;
        _storage = storage;
        _emailSettings = emailSettings;
        _cache = cache;
    }

    private string? GetUserId() => User.FindFirst("sub")?.Value
        ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    public const int MessageMax = 10_000;

    /// <summary>
    /// Submit feedback, or a support request: the same form (launch-bot #308, 4 Dec 2026). Allows anonymous
    /// submissions. Saves the Feedback row (admin Feedback, unchanged) and emails the support inbox with Reply-To set to
    /// the person. Signed out, a reply email is required. Rate limited (<see cref="SupportLimit"/>); a bot that fills
    /// the hidden <c>website</c> field is answered as if sent, and nothing is kept or sent. No IP address is stored.
    /// </summary>
    [HttpPost]
    [AllowAnonymous]
    [RequestSizeLimit(8 * 1024 * 1024)]
    public async Task<ActionResult<FeedbackDto>> CreateFeedback([FromBody] CreateFeedbackDto dto, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (!string.IsNullOrWhiteSpace(dto.Website))
        {
            _logger.LogWarning("[Support] honeypot filled; nothing kept or sent (user={UserId})", userId ?? "anonymous");
            var now = DateTime.UtcNow;
            return StatusCode(StatusCodes.Status201Created, new FeedbackDto(Guid.NewGuid(), null, null, SupportTopics.Normalize(dto.Type),
                "", null, null, null, "new", null, null, now));
        }

        if (string.IsNullOrWhiteSpace(dto.Message))
            return BadRequest(new { message = "Write a message.", code = "message-required" });
        if (dto.Message.Length > MessageMax)
            return BadRequest(new { message = $"The message is longer than {MessageMax:N0} characters.", code = "message-too-long" });

        // Where to reply: the account's address when signed in (the form shows it, read-only); else the one typed.
        string? replyEmail = null;
        if (userId is not null)
            replyEmail = await _db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct)
                ?? User.FindFirst("email")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value;
        if (string.IsNullOrWhiteSpace(replyEmail)) replyEmail = dto.ReplyEmail?.Trim();
        if (string.IsNullOrWhiteSpace(replyEmail))
            return BadRequest(new { message = "Enter the email address we should reply to.", code = "reply-email-required" });
        if (replyEmail.Length > 320 || !System.Net.Mail.MailAddress.TryCreate(replyEmail, out var parsed) || parsed.Address != replyEmail || !replyEmail.Contains('.'))
            return BadRequest(new { message = "That email address doesn't look right.", code = "reply-email-invalid" });

        var shot = SupportScreenshot.Parse(dto.Screenshot);
        if (shot.Error is not null)
            return BadRequest(new { message = shot.Error, code = "screenshot-invalid" });

        if (!await SupportLimit.TryTakeAsync(_cache, SupportLimit.Who(userId, ClientAddress()), ct))
        {
            Response.Headers.RetryAfter = "600";
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                message = $"You've sent several messages in a short time. Wait a few minutes and try again, or write to {SupportAddress}.",
                code = "support-rate-limited",
            });
        }

        var type = SupportTopics.Normalize(dto.Type);
        var feedbackId = Guid.NewGuid();

        // The screenshot is stored like any upload and linked; never in the email itself.
        string? screenshotUrl = null;
        if (shot.Bytes is not null)
        {
            var key = $"support/{feedbackId:N}/{Guid.NewGuid():N}.{shot.Ext}";
            try
            {
                using var stream = new MemoryStream(shot.Bytes);
                await _storage.UploadAsync(key, stream, SupportScreenshot.ContentType(shot.Ext!));
                screenshotUrl = Absolute(_storage.GetPublicUrl(key));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Support] screenshot for {Id} could not be stored; sending without it", feedbackId);
            }
        }

        var metadata = Merge(dto.Metadata, new Dictionary<string, object?>
        {
            ["replyEmail"] = replyEmail,
            ["screenshot"] = screenshotUrl,
            ["source"] = "contact-form",
        });

        var feedback = new Feedback
        {
            Id = feedbackId,
            UserId = userId,
            Type = type,
            Message = dto.Message.Trim(),
            Page = dto.Page,
            BlockType = dto.BlockType,
            BlockId = dto.BlockId,
            DocumentId = dto.DocumentId,
            Status = "new",
            Metadata = metadata,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.Feedback.Add(feedback);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Feedback {Id} submitted (type={Type}, user={UserId})", feedback.Id, feedback.Type, feedback.UserId ?? "anonymous");

        // The email to the support inbox. The row is kept either way: a send that fails is logged (and in email_log).
        try
        {
            var mail = await MailContentAsync(feedback, replyEmail, screenshotUrl, ct);
            await _email.SendSupportRequestAsync(SupportAddress, replyEmail, mail.Subject, mail.Html, mail.Text, mail.LogSubject, userId ?? "anonymous");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Support] the email for feedback {Id} could not be sent; the row is in admin Feedback", feedback.Id);
        }

        var result = MapToDto(feedback, userName: null);
        return CreatedAtAction(nameof(GetFeedback), new { id = feedback.Id }, result);
    }

    private string SupportAddress => _config["Support:Address"] is { Length: > 0 } a ? a : "support@liliaeditor.com";

    /// <summary>The caller's address, for the rate limit only. Behind the tunnel the connection is local, so
    /// Cloudflare's header names the visitor; anywhere else the connection itself does.</summary>
    private string? ClientAddress()
    {
        var remote = HttpContext.Connection.RemoteIpAddress;
        var cf = Request.Headers["CF-Connecting-IP"].FirstOrDefault();
        if ((remote is null || System.Net.IPAddress.IsLoopback(remote)) && !string.IsNullOrWhiteSpace(cf)) return cf.Trim();
        return remote?.ToString();
    }

    private string Absolute(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? url
            : _emailSettings.BaseUrl.TrimEnd('/') + "/" + url.TrimStart('/');

    private static readonly HashSet<string> NoIpKeys = new(["ip", "ipAddress", "clientIp", "remoteIp", "remoteAddress"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The client's metadata (an object, else kept under "client"), with the form's own fields over it.</summary>
    private static JsonDocument Merge(JsonElement? client, Dictionary<string, object?> extra)
    {
        var map = new Dictionary<string, object?>();
        if (client is { ValueKind: JsonValueKind.Object } obj)
            foreach (var p in obj.EnumerateObject()) map[p.Name] = p.Value.Clone();
        else if (client is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } other)
            map["client"] = other.Clone();
        // Never an IP address on the row, whatever a client sends.
        foreach (var k in map.Keys.Where(k => NoIpKeys.Contains(k)).ToList())
            map.Remove(k);
        foreach (var (k, v) in extra)
            if (v is not null) map[k] = v;
        return JsonSerializer.SerializeToDocument(map);
    }

    private static string? Str(JsonElement root, params string[] path)
    {
        var el = root;
        foreach (var p in path)
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(p, out el)) return null;
        var s = el.ValueKind switch { JsonValueKind.String => el.GetString(), JsonValueKind.Number => el.GetRawText(), _ => null };
        return s is { Length: > 300 } ? s[..300] + "…" : s;
    }

    private async Task<SupportMailContent> MailContentAsync(Feedback f, string replyEmail, string? screenshotUrl, CancellationToken ct)
    {
        var meta = f.Metadata?.RootElement ?? default;
        string? plan = null;
        if (f.UserId is not null)
        {
            try { plan = (await _entitlements.GetActivePlanAsync(f.UserId, ct))?.DisplayName; }
            catch (Exception ex) { _logger.LogDebug(ex, "[Support] plan lookup failed for {User}", f.UserId); }
        }
        // The title only for the person's own document: a document id alone never makes us email someone's title.
        string? title = null;
        if (f.UserId is not null && Guid.TryParse(f.DocumentId, out var docId))
            title = await _db.Documents.AsNoTracking().Where(d => d.Id == docId && d.OwnerId == f.UserId).Select(d => d.Title).FirstOrDefaultAsync(ct);
        var browser = Str(meta, "userAgent") is { } ua ? ua + (Str(meta, "viewport") is { } vp ? $" ({vp})" : "") : null;
        var adminBase = _config["Support:AdminFeedbackUrl"] is { Length: > 0 } u ? u : "https://admin.liliaeditor.com/feedback";
        return new SupportMailContent(
            Topic: f.Type, Message: f.Message, ReplyEmail: replyEmail,
            Plan: f.UserId is null ? "signed out" : plan,
            Page: f.Page, AppVersion: Str(meta, "appVersion"), ApiVersion: ApiVersion,
            DocumentId: f.DocumentId, DocumentTitle: title,
            ErrorId: Str(meta, "error", "id"), ErrorMessage: Str(meta, "error", "message"),
            Browser: browser, AdminUrl: $"{adminBase}#{f.Id}", ScreenshotUrl: screenshotUrl, SignedIn: f.UserId is not null);
    }

    private static readonly string? ApiVersion = typeof(FeedbackController).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;

    /// <summary>
    /// List feedback with optional filters.
    /// </summary>
    // Triage is for operators (Auth:Admins): it asked only for a login, so any signed-in account
    // could read, change and count everyone's feedback (16 Oct).
    [HttpGet]
    [Authorize(Policy = Lilia.Api.Security.AdminPolicy.Name)]
    public async Task<ActionResult<List<FeedbackDto>>> ListFeedback(
        [FromQuery] string? status,
        [FromQuery] string? type,
        [FromQuery] int limit = 50,
        [FromQuery] int offset = 0)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var query = _db.Feedback
            .Include(f => f.User)
            .AsQueryable();

        if (!string.IsNullOrEmpty(status))
            query = query.Where(f => f.Status == status);

        if (!string.IsNullOrEmpty(type))
            query = query.Where(f => f.Type == type);

        var items = await query
            .OrderByDescending(f => f.CreatedAt)
            .Skip(offset)
            .Take(Math.Min(limit, 200))
            .ToListAsync();

        var dtos = items.Select(f => MapToDto(f, f.User?.Name)).ToList();
        return Ok(dtos);
    }

    /// <summary>
    /// Get a single feedback entry by ID.
    /// </summary>
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<FeedbackDto>> GetFeedback(Guid id)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var feedback = await _db.Feedback
            .Include(f => f.User)
            .FirstOrDefaultAsync(f => f.Id == id);

        // The author's own, or an admin's: anyone else gets the same 404 as a missing one.
        if (feedback == null
            || (feedback.UserId != userId && !Lilia.Api.Security.AdminPolicy.IsAdmin(User, _config["Auth:Admins"])))
            return NotFound();

        return Ok(MapToDto(feedback, feedback.User?.Name));
    }

    /// <summary>
    /// Update feedback status or add an admin response.
    /// </summary>
    [HttpPatch("{id:guid}")]
    [Authorize(Policy = Lilia.Api.Security.AdminPolicy.Name)]
    public async Task<ActionResult<FeedbackDto>> UpdateFeedback(Guid id, [FromBody] UpdateFeedbackDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var feedback = await _db.Feedback
            .Include(f => f.User)
            .FirstOrDefaultAsync(f => f.Id == id);

        if (feedback == null) return NotFound();

        var validStatuses = new[] { "new", "acknowledged", "in-progress", "resolved", "dismissed" };

        if (!string.IsNullOrEmpty(dto.Status))
        {
            if (!validStatuses.Contains(dto.Status))
                return BadRequest($"Invalid status. Valid values: {string.Join(", ", validStatuses)}");
            feedback.Status = dto.Status;
        }

        if (dto.Response != null)
            feedback.Response = dto.Response;

        feedback.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return Ok(MapToDto(feedback, feedback.User?.Name));
    }

    /// <summary>
    /// Get summary counts by type and status.
    /// </summary>
    [HttpGet("stats")]
    [Authorize(Policy = Lilia.Api.Security.AdminPolicy.Name)]
    public async Task<ActionResult<object>> GetStats()
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var byStatus = await _db.Feedback
            .GroupBy(f => f.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync();

        var byType = await _db.Feedback
            .GroupBy(f => f.Type)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .ToListAsync();

        var total = await _db.Feedback.CountAsync();

        return Ok(new
        {
            total,
            byStatus = byStatus.ToDictionary(x => x.Status, x => x.Count),
            byType = byType.ToDictionary(x => x.Type, x => x.Count)
        });
    }

    private static FeedbackDto MapToDto(Feedback f, string? userName)
    {
        JsonElement? metadata = null;
        if (f.Metadata != null)
            metadata = f.Metadata.RootElement.Clone();

        return new FeedbackDto(
            Id: f.Id,
            UserId: f.UserId,
            UserName: userName,
            Type: f.Type,
            Message: f.Message,
            Page: f.Page,
            BlockType: f.BlockType,
            DocumentId: f.DocumentId,
            Status: f.Status,
            Response: f.Response,
            Metadata: metadata,
            CreatedAt: f.CreatedAt
        );
    }
}

using System.Text.Json;

namespace Lilia.Core.DTOs;

/// <param name="ReplyEmail">Where to answer: required when signed out; signed in, the account's email is used.</param>
/// <param name="Screenshot">Optional: one PNG, JPEG or WebP image as a data URL, at most 5 MB (stored, linked, never inlined).</param>
/// <param name="Website">A field people never see: a bot that fills it is thanked and nothing is kept or sent.</param>
public record CreateFeedbackDto(
    string Type,
    string Message,
    string? Page,
    string? BlockType,
    string? BlockId,
    string? DocumentId,
    JsonElement? Metadata,
    string? ReplyEmail = null,
    string? Screenshot = null,
    string? Website = null
);

public record FeedbackDto(
    Guid Id,
    string? UserId,
    string? UserName,
    string Type,
    string Message,
    string? Page,
    string? BlockType,
    string? DocumentId,
    string Status,
    string? Response,
    JsonElement? Metadata,
    DateTime CreatedAt
);

public record UpdateFeedbackDto(
    string? Status,
    string? Response
);

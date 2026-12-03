using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

/// <summary>Every email sent, one row each (3 Dec 2026; <see cref="EmailLogEntry"/>). No foreign key: rows are written in
/// the background, some have only an address, and erasure deletes an account's rows explicitly.</summary>
public class EmailLogConfiguration : IEntityTypeConfiguration<EmailLogEntry>
{
    public void Configure(EntityTypeBuilder<EmailLogEntry> builder)
    {
        builder.ToTable("email_log");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasColumnName("id").UseIdentityByDefaultColumn();
        builder.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(e => e.UserId).HasColumnName("user_id").HasMaxLength(255);
        builder.Property(e => e.ToAddress).HasColumnName("to_address").HasMaxLength(320).IsRequired();
        builder.Property(e => e.Kind).HasColumnName("kind").HasMaxLength(20).IsRequired();
        builder.Property(e => e.TemplateKey).HasColumnName("template_key").HasMaxLength(40);
        builder.Property(e => e.Subject).HasColumnName("subject").HasMaxLength(200).IsRequired();
        builder.Property(e => e.Provider).HasColumnName("provider").HasMaxLength(20).IsRequired();
        builder.Property(e => e.ProviderMessageId).HasColumnName("provider_message_id").HasMaxLength(100);
        builder.Property(e => e.Status).HasColumnName("status").HasMaxLength(10).IsRequired();
        builder.Property(e => e.Error).HasColumnName("error").HasMaxLength(300);
        builder.Property(e => e.ReplyTo).HasColumnName("reply_to").HasMaxLength(320);
        builder.Property(e => e.TriggeredBy).HasColumnName("triggered_by").HasMaxLength(120).IsRequired();
        builder.Property(e => e.Route).HasColumnName("route").HasMaxLength(60);
        builder.Property(e => e.Attempts).HasColumnName("attempts");
        builder.Property(e => e.FallbackUsed).HasColumnName("fallback_used");
        builder.Property(e => e.DurationMs).HasColumnName("duration_ms");

        // An account's emails (the admin's account page), the recent list and the purge (by time), and an address's.
        builder.HasIndex(e => new { e.UserId, e.CreatedAt }).HasDatabaseName("ix_email_log_user_created");
        builder.HasIndex(e => e.CreatedAt).HasDatabaseName("ix_email_log_created");
        builder.HasIndex(e => e.ToAddress).HasDatabaseName("ix_email_log_to");
    }
}

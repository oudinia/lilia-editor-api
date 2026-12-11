using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

/// <summary>The desktop app's sessions (Dec 2026).</summary>
public class DesktopSessionConfiguration : IEntityTypeConfiguration<DesktopSession>
{
    public void Configure(EntityTypeBuilder<DesktopSession> builder)
    {
        builder.ToTable("desktop_sessions");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
        builder.Property(s => s.UserId).HasColumnName("user_id").HasMaxLength(255).IsRequired();
        builder.Property(s => s.DeviceName).HasColumnName("device_name").HasMaxLength(100).IsRequired();
        builder.Property(s => s.Platform).HasColumnName("platform").HasMaxLength(20).IsRequired();
        builder.Property(s => s.AppVersion).HasColumnName("app_version").HasMaxLength(40).IsRequired();
        builder.Property(s => s.AccessHash).HasColumnName("access_hash").HasMaxLength(64).IsRequired();
        builder.Property(s => s.AccessExpiresAt).HasColumnName("access_expires_at");
        builder.Property(s => s.RefreshHash).HasColumnName("refresh_hash").HasMaxLength(64).IsRequired();
        builder.Property(s => s.PreviousRefreshHash).HasColumnName("previous_refresh_hash").HasMaxLength(64);
        builder.Property(s => s.IdleExpiresAt).HasColumnName("idle_expires_at");
        builder.Property(s => s.ExpiresAt).HasColumnName("expires_at");
        builder.Property(s => s.TwoStepPassed).HasColumnName("two_step_passed");
        builder.Property(s => s.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(s => s.LastUsedAt).HasColumnName("last_used_at");
        builder.Property(s => s.EndedAt).HasColumnName("ended_at");
        builder.Property(s => s.EndReason).HasColumnName("end_reason").HasMaxLength(40);
        builder.HasIndex(s => s.AccessHash).IsUnique().HasDatabaseName("ix_desktop_sessions_access");
        builder.HasIndex(s => s.RefreshHash).IsUnique().HasDatabaseName("ix_desktop_sessions_refresh");
        builder.HasIndex(s => s.PreviousRefreshHash).HasDatabaseName("ix_desktop_sessions_previous_refresh");
        builder.HasIndex(s => s.UserId).HasDatabaseName("ix_desktop_sessions_user");
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>The desktop app's one-time sign-in codes (Dec 2026).</summary>
public class DesktopCodeConfiguration : IEntityTypeConfiguration<DesktopCode>
{
    public void Configure(EntityTypeBuilder<DesktopCode> builder)
    {
        builder.ToTable("desktop_codes");
        builder.HasKey(c => c.CodeHash);
        builder.Property(c => c.CodeHash).HasColumnName("code_hash").HasMaxLength(64);
        builder.Property(c => c.UserId).HasColumnName("user_id").HasMaxLength(255).IsRequired();
        builder.Property(c => c.BrowserSessionId).HasColumnName("browser_session_id").HasMaxLength(255);
        builder.Property(c => c.CodeChallenge).HasColumnName("code_challenge").HasMaxLength(64).IsRequired();
        builder.Property(c => c.RedirectPort).HasColumnName("redirect_port");
        builder.Property(c => c.TwoStepPassed).HasColumnName("two_step_passed");
        builder.Property(c => c.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(c => c.ExpiresAt).HasColumnName("expires_at");
        builder.Property(c => c.UsedAt).HasColumnName("used_at");
        builder.HasIndex(c => c.ExpiresAt).HasDatabaseName("ix_desktop_codes_expires");
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

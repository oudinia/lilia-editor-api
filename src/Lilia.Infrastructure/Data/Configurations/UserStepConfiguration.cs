using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

/// <summary>A person's journey, step by step (30 Nov 2026; <see cref="UserStep"/>). No foreign key: steps are written in
/// the background and may arrive for an account whose row is mid-creation; erasure deletes them explicitly.</summary>
public class UserStepConfiguration : IEntityTypeConfiguration<UserStep>
{
    public void Configure(EntityTypeBuilder<UserStep> builder)
    {
        builder.ToTable("user_steps");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).HasColumnName("id").UseIdentityByDefaultColumn();
        builder.Property(s => s.UserId).HasColumnName("user_id").HasMaxLength(255).IsRequired();
        builder.Property(s => s.At).HasColumnName("at").IsRequired();
        builder.Property(s => s.Kind).HasColumnName("kind").HasMaxLength(40).IsRequired();
        builder.Property(s => s.Source).HasColumnName("source").HasMaxLength(16).IsRequired();
        builder.Property(s => s.Route).HasColumnName("route").HasMaxLength(200);
        builder.Property(s => s.Status).HasColumnName("status");
        builder.Property(s => s.DurationMs).HasColumnName("duration_ms");
        builder.Property(s => s.SessionId).HasColumnName("session_id").HasMaxLength(64);
        builder.Property(s => s.Detail).HasColumnName("detail").HasMaxLength(200);
        builder.Property(s => s.DocumentId).HasColumnName("document_id");

        builder.HasIndex(s => new { s.UserId, s.At }).HasDatabaseName("ix_user_steps_user_at");
        // The purge and the cross-user view read by time.
        builder.HasIndex(s => s.At).HasDatabaseName("ix_user_steps_at");
    }
}

public class UserStepDayConfiguration : IEntityTypeConfiguration<UserStepDay>
{
    public void Configure(EntityTypeBuilder<UserStepDay> builder)
    {
        builder.ToTable("user_step_days");
        builder.HasKey(d => new { d.UserId, d.Day, d.Kind });
        builder.Property(d => d.UserId).HasColumnName("user_id").HasMaxLength(255);
        builder.Property(d => d.Day).HasColumnName("day");
        builder.Property(d => d.Kind).HasColumnName("kind").HasMaxLength(40);
        builder.Property(d => d.Count).HasColumnName("count");
        builder.Property(d => d.Errors).HasColumnName("errors");
        builder.Property(d => d.TotalMs).HasColumnName("total_ms");
        builder.HasIndex(d => d.Day).HasDatabaseName("ix_user_step_days_day");
    }
}

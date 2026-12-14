using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

/// <summary>
/// The actions people took, one row each (14 Dec 2026; <see cref="ActivityEntry"/>). No foreign key, as user_steps: rows
/// are written in the background and may arrive for an account mid-creation; erasure deletes them explicitly. No
/// content column at all.
/// </summary>
public class ActivityEntryConfiguration : IEntityTypeConfiguration<ActivityEntry>
{
    public void Configure(EntityTypeBuilder<ActivityEntry> builder)
    {
        builder.ToTable("activity_events");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasColumnName("id").UseIdentityByDefaultColumn();
        builder.Property(e => e.At).HasColumnName("at").IsRequired();
        builder.Property(e => e.UserId).HasColumnName("user_id").HasMaxLength(255);
        builder.Property(e => e.Source).HasColumnName("source").HasMaxLength(8).IsRequired();
        builder.Property(e => e.Action).HasColumnName("action").HasMaxLength(200).IsRequired();
        builder.Property(e => e.DocumentId).HasColumnName("document_id");
        builder.Property(e => e.App).HasColumnName("app").HasMaxLength(40);
        builder.Property(e => e.Result).HasColumnName("result").HasMaxLength(16);
        builder.Property(e => e.ElapsedMs).HasColumnName("elapsed_ms");

        // The feed and the retention read by time, newest first; a person's timeline by person, then time.
        builder.HasIndex(e => e.At).IsDescending().HasDatabaseName("ix_activity_events_at");
        builder.HasIndex(e => new { e.UserId, e.At }).IsDescending(false, true).HasDatabaseName("ix_activity_events_user_at");
    }
}

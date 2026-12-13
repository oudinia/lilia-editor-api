using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

/// <summary>The 12-month Pro passes and their promotion seats (12 Dec 2026).</summary>
public class ProPassConfiguration : IEntityTypeConfiguration<ProPass>
{
    public void Configure(EntityTypeBuilder<ProPass> builder)
    {
        builder.ToTable("pro_passes", t =>
        {
            t.HasCheckConstraint("ck_pro_pass_status", "status IN ('reserved','paid','released')");
            t.HasCheckConstraint("ck_pro_pass_offer", "offer IN ('regular','promotion')");
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
        builder.Property(p => p.UserId).HasColumnName("user_id").HasMaxLength(255).IsRequired();
        builder.Property(p => p.Offer).HasColumnName("offer").HasMaxLength(20).IsRequired();
        builder.Property(p => p.PromotionId).HasColumnName("promotion_id");
        builder.Property(p => p.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
        builder.Property(p => p.StripeSessionId).HasColumnName("stripe_session_id").HasMaxLength(255);
        builder.Property(p => p.ReservedUntil).HasColumnName("reserved_until");
        builder.Property(p => p.AmountPaid).HasColumnName("amount_paid");
        builder.Property(p => p.Currency).HasColumnName("currency").HasMaxLength(3);
        builder.Property(p => p.StartsAt).HasColumnName("starts_at");
        builder.Property(p => p.EndsAt).HasColumnName("ends_at");
        builder.Property(p => p.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(p => p.PaidAt).HasColumnName("paid_at");

        // A Checkout session grants once, whatever the webhook does.
        builder.HasIndex(p => p.StripeSessionId).IsUnique().HasDatabaseName("ux_pro_passes_stripe_session");
        builder.HasIndex(p => new { p.PromotionId, p.Status }).HasDatabaseName("ix_pro_passes_promotion_status");
        builder.HasIndex(p => p.UserId).HasDatabaseName("ix_pro_passes_user");

        builder.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(p => p.Promotion).WithMany().HasForeignKey(p => p.PromotionId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>The promotion windows an admin sets (12 Dec 2026); none by default.</summary>
public class PromotionConfiguration : IEntityTypeConfiguration<Promotion>
{
    public void Configure(EntityTypeBuilder<Promotion> builder)
    {
        builder.ToTable("promotions", t =>
        {
            t.HasCheckConstraint("ck_promotion_window", "ends_at > starts_at");
            t.HasCheckConstraint("ck_promotion_seats", "seats >= 0");
            t.HasCheckConstraint("ck_promotion_ai_credits", "ai_credits_per_month >= 0");
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
        builder.Property(p => p.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
        builder.Property(p => p.StartsAt).HasColumnName("starts_at").IsRequired();
        builder.Property(p => p.EndsAt).HasColumnName("ends_at").IsRequired();
        builder.Property(p => p.Seats).HasColumnName("seats").HasDefaultValue(100).IsRequired();
        builder.Property(p => p.AiCreditsPerMonth).HasColumnName("ai_credits_per_month").HasDefaultValue(400).IsRequired();
        builder.Property(p => p.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(p => p.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
        builder.HasIndex(p => new { p.StartsAt, p.EndsAt }).HasDatabaseName("ix_promotions_window");
    }
}

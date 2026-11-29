using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

public class AskCreditPackConfiguration : IEntityTypeConfiguration<AskCreditPack>
{
    public void Configure(EntityTypeBuilder<AskCreditPack> builder)
    {
        builder.ToTable("ask_credit_packs", t =>
        {
            t.HasCheckConstraint("ck_ask_credit_pack_kind", "pack IN ('small','large')");
            t.HasCheckConstraint("ck_ask_credit_pack_used", "used >= 0 AND used <= credits");
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
        builder.Property(p => p.UserId).HasColumnName("user_id").HasMaxLength(255).IsRequired();
        builder.Property(p => p.Pack).HasColumnName("pack").HasMaxLength(10).IsRequired();
        builder.Property(p => p.Credits).HasColumnName("credits").IsRequired();
        builder.Property(p => p.Used).HasColumnName("used").HasDefaultValue(0).IsRequired();
        builder.Property(p => p.StripeSessionId).HasColumnName("stripe_session_id").HasMaxLength(255).IsRequired();
        builder.Property(p => p.AmountPaid).HasColumnName("amount_paid");
        builder.Property(p => p.Currency).HasColumnName("currency").HasMaxLength(3);
        builder.Property(p => p.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        builder.Property(p => p.ExpiresAt).HasColumnName("expires_at").IsRequired();

        builder.HasIndex(p => new { p.UserId, p.ExpiresAt }).HasDatabaseName("ix_ask_credit_packs_user_expiry");
        // A Checkout session credits once, whatever the webhook does.
        builder.HasIndex(p => p.StripeSessionId).IsUnique().HasDatabaseName("ux_ask_credit_packs_stripe_session");

        builder.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

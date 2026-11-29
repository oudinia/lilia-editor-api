using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

public class AccountMarkConfiguration : IEntityTypeConfiguration<AccountMark>
{
    public void Configure(EntityTypeBuilder<AccountMark> builder)
    {
        builder.ToTable("account_marks", t => t.HasCheckConstraint("ck_account_mark_kind", "kind IN ('real','test')"));
        builder.HasKey(m => m.UserId);
        builder.Property(m => m.UserId).HasColumnName("user_id").HasMaxLength(255);
        builder.Property(m => m.Kind).HasColumnName("kind").HasMaxLength(10).IsRequired();
        builder.Property(m => m.AdminEmail).HasColumnName("admin_email").HasMaxLength(255).IsRequired();
        builder.Property(m => m.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");

        // The mark goes with the account.
        builder.HasOne<User>().WithOne().HasForeignKey<AccountMark>(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lilia.Infrastructure.Data.Configurations;

/// <summary><c>typst_documents</c> (12 Dec 2026, Lilia for Typst PoC 1): one row per Typst document, deleted with it.</summary>
public class TypstDocumentConfiguration : IEntityTypeConfiguration<TypstDocument>
{
    public void Configure(EntityTypeBuilder<TypstDocument> builder)
    {
        builder.ToTable("typst_documents");
        builder.HasKey(t => t.DocumentId);
        builder.Property(t => t.DocumentId).HasColumnName("document_id");
        builder.Property(t => t.TypstVersion).HasColumnName("typst_version").HasMaxLength(20).IsRequired();
        builder.Property(t => t.Setup).HasColumnName("setup").HasDefaultValue("").IsRequired();
        builder.Property(t => t.StructureRev).HasColumnName("structure_rev").HasDefaultValue(0);
        builder.HasOne(t => t.Document).WithOne().HasForeignKey<TypstDocument>(t => t.DocumentId).OnDelete(DeleteBehavior.Cascade);
        // The documents' soft-delete filter, matched: a trashed document's Typst rows are hidden with it.
        builder.HasQueryFilter(t => t.Document!.DeletedAt == null);
    }
}

/// <summary>
/// <c>typst_blocks</c> (12 Dec 2026, Lilia for Typst PoC 1). <c>sort_key</c> uses the "C" collation: a fractional
/// index is ordered byte by byte, which a language collation (en_US) does not do.
/// </summary>
public class TypstBlockConfiguration : IEntityTypeConfiguration<TypstBlock>
{
    public void Configure(EntityTypeBuilder<TypstBlock> builder)
    {
        builder.ToTable("typst_blocks");
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
        builder.Property(b => b.DocumentId).HasColumnName("document_id").IsRequired();
        builder.Property(b => b.SortKey).HasColumnName("sort_key").HasMaxLength(200).UseCollation("C").IsRequired();
        builder.Property(b => b.Kind).HasColumnName("kind").HasMaxLength(30).IsRequired();
        builder.Property(b => b.Source).HasColumnName("source").HasDefaultValue("").IsRequired();
        builder.Property(b => b.SourceHash).HasColumnName("source_hash").HasMaxLength(64).IsRequired();
        builder.Property(b => b.Rev).HasColumnName("rev").HasDefaultValue(1);
        builder.Property(b => b.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
        builder.Property(b => b.UpdatedBy).HasColumnName("updated_by").HasMaxLength(255);
        builder.HasIndex(b => new { b.DocumentId, b.SortKey });
        builder.HasOne(b => b.Document).WithMany().HasForeignKey(b => b.DocumentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasQueryFilter(b => b.Document!.DeletedAt == null);
    }
}

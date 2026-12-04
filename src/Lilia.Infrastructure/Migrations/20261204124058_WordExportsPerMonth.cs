using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// Word exports a month by plan (the owner, 4 Dec 2026): Free 3 Word (.docx) exports a calendar month, counted like
    /// the imports; every other plan -1 (unlimited). PDF, LaTeX, HTML and Markdown exports have no cap. Data only; the
    /// model is unchanged. Down removes the key, which the API reads as no limit.
    /// </summary>
    public partial class WordExportsPerMonth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = jsonb_set(caps, '{wordExportsPerMonth}', '3'), updated_at = NOW() WHERE slug = 'free';
UPDATE plans SET caps = jsonb_set(caps, '{wordExportsPerMonth}', '-1'), updated_at = NOW() WHERE slug <> 'free';
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = caps - 'wordExportsPerMonth', updated_at = NOW();
");
        }
    }
}

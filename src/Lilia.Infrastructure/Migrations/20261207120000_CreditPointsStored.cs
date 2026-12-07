using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// Stores every connector point value in the free and pro plans (the owner, 7 Dec 2026: "all should be adjustable
    /// through the admin tool"), so the admin's Credits page shows each number instead of an empty "default". The values
    /// are the API's defaults of the same day, Free's PDF export at 1 (the owner, 7 Dec: a trial can end with a PDF).
    /// A key a plan already holds is kept (set from the admin). Data only; the model is unchanged.
    /// </summary>
    public partial class CreditPointsStored : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}',
  '{""paragraph"": 0, ""heading"": 0, ""otherBlock"": 0, ""equation"": 1, ""figureOrTable"": 2, ""otherEdit"": 0, ""check"": 2, ""export.pdf"": 1, ""export.docx"": -1, ""export.tex"": -1, ""export.zip"": -1, ""export.html"": -1, ""export.md"": -1, ""import.perUnit"": 2, ""import.unitBlocks"": 25, ""import.ocr"": -1}'::jsonb
  || COALESCE(caps->'creditPoints', '{}'::jsonb)), updated_at = NOW() WHERE slug = 'free';
UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}',
  '{""paragraph"": 0, ""heading"": 0, ""otherBlock"": 0, ""equation"": 1, ""figureOrTable"": 2, ""otherEdit"": 0, ""check"": 1, ""export.pdf"": 1, ""export.docx"": 2, ""export.tex"": 1, ""export.zip"": 1, ""export.html"": 1, ""export.md"": 1, ""import.perUnit"": 2, ""import.unitBlocks"": 25, ""import.ocr"": 5}'::jsonb
  || COALESCE(caps->'creditPoints', '{}'::jsonb)), updated_at = NOW() WHERE slug = 'pro';
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}

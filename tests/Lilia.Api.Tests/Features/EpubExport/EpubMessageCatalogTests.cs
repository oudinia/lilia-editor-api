using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Features.EpubValidate;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The validator's plain-language messages (12 Dec 2026, the EPUB validator, step 2): every entry of
/// <c>epub-messages.json</c> is well-formed and complete, a known id maps to its texts (EPUBCheck's and Ace's spellings
/// alike), an unknown id keeps the checker's own text, and the grouped view counts by category.
/// </summary>
public class EpubMessageCatalogTests
{
    private static readonly EpubMessageCatalog Catalog = EpubMessageCatalog.Default;

    // EPUBCheck: three capitals, a hyphen, three digits, and at most a lower-case letter (RSC-007w, OPF-004c).
    private static readonly Regex EpubCheckId = new(@"^(RSC|OPF|HTM|NAV|NCX|CSS|PKG|MED|ACC|CHK)-\d{3}[a-z]?$", RegexOptions.Compiled);

    // Ace: axe's rule ids and Ace's own (epub-…, metadata-…), lower-case words joined by hyphens; one of Ace's keeps a
    // capital (metadata-accessibilityFeature-printPageNumbers-…).
    private static readonly Regex AceId = new(@"^[a-z][A-Za-z]*(-[a-z0-9][A-Za-z0-9]*)*$", RegexOptions.Compiled);

    [Fact]
    public void Every_entry_is_well_formed_and_has_every_field()
    {
        Catalog.Messages.Should().HaveCountGreaterThanOrEqualTo(60, "the most frequent ids, about sixty, are covered");
        Catalog.Languages.Should().Contain(EpubMessageCatalog.DefaultLanguage);
        foreach (var m in Catalog.Messages)
        {
            m.Tool.Should().BeOneOf("epubcheck", "ace");
            (m.Tool == "epubcheck" ? EpubCheckId : AceId).IsMatch(m.Id).Should().BeTrue($"{m.Tool} id '{m.Id}' is well-formed");
            m.Category.Should().BeOneOf(EpubMessageCatalog.Categories);
            if (m.Tool == "ace") m.Category.Should().Be(EpubMessageCatalog.Accessibility, m.Id);
            else m.Category.Should().NotBe(EpubMessageCatalog.Accessibility, $"{m.Id}: an EPUBCheck message blocks stores or warns");
            m.Texts.Should().ContainKey(EpubMessageCatalog.DefaultLanguage, m.Id);
            foreach (var (lang, t) in m.Texts)
            {
                Catalog.Languages.Should().Contain(lang, $"{m.Id} has texts in a declared language");
                foreach (var (field, value) in new[] { ("title", t.Title), ("meaning", t.Meaning), ("fix", t.Fix) })
                {
                    value.Should().NotBeNullOrWhiteSpace($"{m.Id} ({lang}) has a {field}");
                    value.Should().Be(value.Trim(), $"{m.Id} ({lang}) {field} has no stray spaces");
                }
                t.Title.Length.Should().BeLessThanOrEqualTo(90, $"{m.Id}: a title is short");
                t.Title.Should().NotEndWith(".", $"{m.Id}: a title is not a sentence");
                t.Meaning.Should().EndWith(".", $"{m.Id}: the meaning is a sentence");
                t.Fix.Should().EndWith(".", $"{m.Id}: the fix is a sentence");
                (t.Meaning.Length + t.Fix.Length).Should().BeLessThanOrEqualTo(400, $"{m.Id}: one or two short sentences each");
            }
        }
        Catalog.Messages.Select(m => (m.Tool, m.Id.ToLowerInvariant())).Should().OnlyHaveUniqueItems();
        foreach (var c in EpubMessageCatalog.Categories)
        {
            Catalog.Category(c).Label.Should().NotBeNullOrWhiteSpace(c);
            Catalog.Category(c).Description.Should().NotBeNullOrWhiteSpace(c);
        }
    }

    [Fact]
    public void The_most_frequent_store_errors_and_accessibility_rules_are_covered()
    {
        foreach (var id in new[] { "RSC-005", "RSC-007", "RSC-008", "RSC-011", "RSC-012", "RSC-016", "OPF-014", "OPF-029", "PKG-006", "NAV-011", "CSS-008", "HTM-011" })
            Catalog.Find("epubcheck", id).Should().NotBeNull(id);
        foreach (var id in new[] { "color-contrast", "image-alt", "link-name", "epub-type-has-matching-role", "metadata-accessmode", "metadata-accessibilitysummary", "pagebreak-label", "heading-order" })
            Catalog.Find("ace", id).Should().NotBeNull(id);
    }

    [Fact]
    public void A_known_id_maps_to_its_plain_texts_whatever_the_spelling()
    {
        var f = new EpubValidationFinding("epubcheck", "error", "RSC-005", "Error while parsing file: element \"blink\" not allowed here", "EPUB/ch1.xhtml", 7, true);
        var plain = Catalog.Plain(f);
        plain.Known.Should().BeTrue();
        plain.Category.Should().Be(EpubMessageCatalog.BlocksStores);
        plain.Title.Should().Be("The markup breaks EPUB's rules");
        plain.Meaning.Should().Contain("Stores refuse");
        plain.Fix.Should().Contain("line shown");
        plain.Where.Should().Be("EPUB/ch1.xhtml, line 7");

        Catalog.Find("epubcheck", "rsc-005").Should().BeSameAs(Catalog.Find("epubcheck", "RSC-005"));
        Catalog.Find("epubcheck", "HTM_058")!.Id.Should().Be("HTM-058", "EPUBCheck names some ids with an underscore");
        Catalog.Find("epubcheck", "RSC-007w")!.Category.Should().Be(EpubMessageCatalog.Warning, "the w suffix is its own id");
        Catalog.Find("epubcheck", "RSC-007")!.Category.Should().Be(EpubMessageCatalog.BlocksStores);
        Catalog.Find("ace", "metadata-accessibilityFeature-printPageNumbers-nopagelist").Should().NotBeNull("Ace keeps a capital in this one");
        Catalog.Find("ace", "Color-Contrast").Should().BeSameAs(Catalog.Find("ace", "color-contrast"));
        Catalog.Find("ace", "RSC-005").Should().BeNull("ids are per checker");

        var ace = Catalog.Plain(new EpubValidationFinding("ace", "serious", "image-alt", "Images must have alternate text", "EPUB/ch2.xhtml", null, true));
        ace.Category.Should().Be(EpubMessageCatalog.Accessibility);
        ace.Title.Should().Be("An image has no text description");
        ace.Where.Should().Be("EPUB/ch2.xhtml", "no line: the file alone");
    }

    [Fact]
    public void An_unknown_id_falls_back_to_the_checkers_own_text()
    {
        var f = new EpubValidationFinding("epubcheck", "error", "OPF-999", "Something EPUBCheck says in its own words.", null, null, true);
        var plain = Catalog.Plain(f);
        plain.Known.Should().BeFalse();
        plain.Title.Should().Be("Something EPUBCheck says in its own words.");
        plain.Meaning.Should().BeNull();
        plain.Fix.Should().BeNull();
        plain.Where.Should().BeNull("no file: the whole book");
        plain.Category.Should().Be(EpubMessageCatalog.BlocksStores, "the category comes from what the checker said");

        Catalog.Plain(new EpubValidationFinding("ace", "minor", "some-new-axe-rule", "Ace's words", "a.xhtml", 3, false))
            .Should().Be(new EpubPlainFinding(EpubMessageCatalog.Accessibility, "Ace's words", null, null, "a.xhtml, line 3", false));
    }

    [Fact]
    public void The_category_comes_from_what_the_checker_said()
    {
        EpubMessageCatalog.CategoryOf("epubcheck", "fatal").Should().Be(EpubMessageCatalog.BlocksStores);
        EpubMessageCatalog.CategoryOf("epubcheck", "error").Should().Be(EpubMessageCatalog.BlocksStores);
        EpubMessageCatalog.CategoryOf("epubcheck", "warning").Should().Be(EpubMessageCatalog.Warning);
        EpubMessageCatalog.CategoryOf("ace", "critical").Should().Be(EpubMessageCatalog.Accessibility);
        EpubMessageCatalog.CategoryOf("ace", "minor").Should().Be(EpubMessageCatalog.Accessibility);
    }

    [Fact]
    public void A_language_without_texts_yet_gets_English()
    {
        var entry = Catalog.Find("epubcheck", "RSC-005")!;
        EpubMessageCatalog.TextOf(entry, "fr").Should().Be(entry.Texts["en"]);
        Catalog.Category(EpubMessageCatalog.Warning, "es").Label.Should().Be("Warnings");
    }

    [Fact]
    public void A_catalog_can_take_another_language_and_a_duplicate_id_is_refused()
    {
        const string two = """
            {"languages":["en","fr"],
             "categories":[{"id":"blocks-stores","texts":{"en":{"label":"Blocks stores","description":"d"},"fr":{"label":"Bloque les librairies","description":"d"}}},
                           {"id":"warning","texts":{"en":{"label":"Warnings","description":"d"}}},
                           {"id":"accessibility","texts":{"en":{"label":"Accessibility","description":"d"}}}],
             "messages":[{"id":"RSC-005","tool":"epubcheck","category":"blocks-stores","texts":{"en":{"title":"T","meaning":"M.","fix":"F."},"fr":{"title":"Le balisage enfreint les règles","meaning":"M.","fix":"F."}}}]}
            """;
        var catalog = EpubMessageCatalog.Parse(new MemoryStream(Encoding.UTF8.GetBytes(two)));
        var f = new EpubValidationFinding("epubcheck", "error", "RSC-005", "raw", "a.xhtml", 1, true);
        catalog.Plain(f, "fr").Title.Should().Be("Le balisage enfreint les règles");
        catalog.Plain(f, "en").Title.Should().Be("T");
        catalog.Category(EpubMessageCatalog.BlocksStores, "fr").Label.Should().Be("Bloque les librairies");

        var dup = two.Replace("\"messages\":[", "\"messages\":[{\"id\":\"rsc_005\",\"tool\":\"epubcheck\",\"category\":\"warning\",\"texts\":{\"en\":{\"title\":\"T\",\"meaning\":\"M.\",\"fix\":\"F.\"}}},");
        var act = () => EpubMessageCatalog.Parse(new MemoryStream(Encoding.UTF8.GetBytes(dup)));
        act.Should().Throw<InvalidOperationException>().WithMessage("*twice*");
    }

    [Fact]
    public void The_view_groups_by_category_with_counts_and_one_issue_per_id()
    {
        var findings = new List<EpubValidationFinding>
        {
            new("epubcheck", "error", "RSC-005", "Error while parsing file: a", "EPUB/ch1.xhtml", 7, true),
            new("epubcheck", "error", "RSC-005", "Error while parsing file: b", "EPUB/ch1.xhtml", 9, true),
            new("epubcheck", "error", "RSC-005", "Error while parsing file: c", "EPUB/ch2.xhtml", 3, true),
            new("epubcheck", "warning", "PKG-010", "spaces", "EPUB/my file.xhtml", null, false),
            new("ace", "serious", "color-contrast", "contrast", "EPUB/ch1.xhtml", 12, true),
            new("ace", "moderate", "metadata-accessibilitysummary", "summary", null, null, false),
            new("ace", "minor", "brand-new-rule", "Ace says so", "EPUB/ch3.xhtml", 1, false),
        };

        var summary = EpubValidationView.Count(findings);
        summary.Should().Be(new EpubValidationView.EpubCategoryCounts(3, 1, 3));

        var groups = EpubValidationView.Groups(findings, Catalog, maxPlaces: 2);
        groups.Select(g => g.Category).Should().Equal(EpubMessageCatalog.BlocksStores, EpubMessageCatalog.Warning, EpubMessageCatalog.Accessibility);
        groups.Select(g => g.Count).Should().Equal(3, 1, 3);
        groups[0].Label.Should().Be("Blocks stores");

        var rsc = groups[0].Issues.Should().ContainSingle().Which;
        rsc.Id.Should().Be("RSC-005");
        rsc.Count.Should().Be(3);
        rsc.Places.Should().Equal("EPUB/ch1.xhtml, line 7", "EPUB/ch1.xhtml, line 9");
        rsc.MorePlaces.Should().Be(1);
        rsc.Known.Should().BeTrue();

        groups[2].Issues.Select(i => i.Id).First().Should().Be("color-contrast", "blocking issues come first");
        var unknown = groups[2].Issues.Single(i => i.Id == "brand-new-rule");
        unknown.Known.Should().BeFalse();
        unknown.Title.Should().Be("Ace says so");

        var report = new EpubValidationReport { Findings = findings };
        EpubValidationView.Verdict(report, summary).Should().StartWith("Stores would refuse this book as it is: 3 problems that stores refuse");
        var clean = new EpubValidationReport { Passed = true };
        EpubValidationView.Verdict(clean, EpubValidationView.Count(clean.Findings)).Should().Be("The book passes: nothing a store would refuse (nothing to fix).");
    }
}

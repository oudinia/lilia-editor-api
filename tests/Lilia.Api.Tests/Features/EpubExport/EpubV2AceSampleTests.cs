using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// Ace on a big book (4 Dec 2026): War and Peace (12,044 blocks) exported with the check ran Ace past its 180 s and the
/// writer was told "The e-book checker isn't available on the server right now". Past <c>EpubExport:AceBlockBudget</c>
/// blocks Ace now reads a sample of the chapters that covers every kind of block in the book; EPUBCheck still reads all.
/// </summary>
public class EpubV2AceSampleTests
{
    private static EpubV2BlockSpan Span(string file, string type, string variant = "", params (string, string)[] constructs) =>
        new(file, 1, 2, 0, Guid.NewGuid(), type, variant, constructs, Array.Empty<string>());

    /// <summary>A novel: 300 chapters of 40 paragraphs and a heading; chapter 200 alone has a table, chapter 250 a figure.</summary>
    private static List<EpubV2BlockSpan> Novel()
    {
        var spans = new List<EpubV2BlockSpan>();
        for (var c = 1; c <= 300; c++)
        {
            var file = $"ch{c:000}.xhtml";
            spans.Add(Span(file, "heading", "", ("xhtml-element", "h1")));
            for (var p = 0; p < 40; p++) spans.Add(Span(file, "paragraph", "", ("xhtml-element", "p")));
            if (c == 200) spans.Add(Span(file, "table", "", ("xhtml-element", "table"), ("xhtml-element", "th")));
            if (c == 250) spans.Add(Span(file, "figure", "", ("xhtml-element", "figure"), ("xhtml-element", "img")));
        }
        return spans;
    }

    [Fact]
    public void A_book_within_the_budget_is_read_whole()
    {
        var spans = Novel().Where(s => string.CompareOrdinal(s.File, "ch020.xhtml") <= 0).ToList();
        EpubV2Gate.AceSample(spans, 2500).Should().BeNull();
        EpubV2Gate.AceSample(Novel(), 0).Should().BeNull("a budget of 0 reads every chapter");
    }

    [Fact]
    public void A_big_book_is_sampled_within_the_budget_and_covers_every_kind_of_block()
    {
        var spans = Novel();
        var sample = EpubV2Gate.AceSample(spans, 2500)!;

        sample.Should().NotBeNull();
        sample.Should().Contain("ch001.xhtml", "the first chapter is always read");
        sample.Should().Contain("ch200.xhtml", "the only table is in it");
        sample.Should().Contain("ch250.xhtml", "the only figure is in it");
        spans.Where(s => sample.Contains(s.File)).Count().Should().BeLessThanOrEqualTo(2500);
        sample.Count.Should().BeGreaterThan(40, "the rest of the budget is spread through the book");
        sample.Should().Contain(f => string.CompareOrdinal(f, "ch280.xhtml") > 0, "the sample reaches the end of the book");
    }

    [Fact]
    public void The_package_given_to_Ace_lists_only_the_sampled_chapters()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <manifest>
                <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
                <item id="c1" href="ch001.xhtml" media-type="application/xhtml+xml"/>
                <item id="c2" href="ch002.xhtml" media-type="application/xhtml+xml"/>
                <item id="c3" href="ch003.xhtml" media-type="application/xhtml+xml"/>
              </manifest>
              <spine><itemref idref="nav"/><itemref idref="c1"/><itemref idref="c2"/><itemref idref="c3"/></spine>
            </package>
            """;
        var result = EpubV2Gate.SpineWithout(opf, new HashSet<string> { "ch002.xhtml" });

        result.Should().Contain("idref=\"nav\"").And.Contain("idref=\"c1\"").And.Contain("idref=\"c3\"");
        result.Should().NotContain("idref=\"c2\"");
        result.Should().Contain("href=\"ch002.xhtml\"", "the manifest keeps the chapter, so links into it still resolve");
    }

    [Fact]
    public void The_navigation_given_to_Ace_links_only_to_the_sampled_chapters()
    {
        // Ace's epub-toc-order rule: a contents link to a chapter missing from Ace's spine read as out of order (the
        // 12,000-block novel's first sampled run failed on it).
        const string nav = """
            <?xml version="1.0" encoding="UTF-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops"><body>
            <nav epub:type="toc"><ol>
              <li><a href="ch001.xhtml">One</a></li>
              <li><a href="ch002.xhtml#b3">Two</a><ol><li><a href="ch002.xhtml#b9">Two, a section</a></li></ol></li>
              <li><a href="ch003.xhtml">Part</a><ol><li><a href="ch004.xhtml">Four</a></li></ol></li>
            </ol></nav></body></html>
            """;
        var result = EpubV2Gate.NavWithout(nav, new HashSet<string> { "ch002.xhtml", "ch003.xhtml" });

        result.Should().Contain("href=\"ch001.xhtml\"").And.Contain("href=\"ch004.xhtml\"");
        result.Should().NotContain("ch002.xhtml").And.NotContain("Two, a section");
        result.Should().NotContain("ch003.xhtml").And.Contain("<span>Part</span>", "an item that keeps a sampled chapter keeps its text");
    }
}

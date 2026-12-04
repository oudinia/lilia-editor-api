using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.EpubImport.Contracts;
using Lilia.Api.Features.EpubImport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;

namespace Lilia.Api.Tests.Features.EpubImport;

/// <summary>
/// The tester's books on the EPUB v2 import (4 Dec 2026), each reduced to the structure that went wrong (no book text):
/// Keats's poetry (Standard Ebooks: <c>br</c> at each line, no-break spaces) came in with <c>\newline</c> as words and
/// <c>Mr.~Leigh Hunt</c> in a heading; Moby-Dick's contents page came in as a heading and a list of chapter names;
/// Hefferon's linear algebra (nested sections, MathML, lists of theorems written with <c>br</c>) gave 19,000-character
/// paragraphs, <c>C~~Core</c> (two no-break spaces, read as strikethrough) and froze the review and the editor.
/// </summary>
public class EpubV2ImportTesterBooksTests : IntegrationTestBase
{
    public EpubV2ImportTesterBooksTests(TestDatabaseFixture fixture) : base(fixture) { }

    private async Task<EpubV2ImportResult> ImportAsync(params string[] bodies)
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        return EpubV2Importer.Read(catalog, new MemoryStream(EpubV2ImportTests.Book("3.0", bodies)));
    }

    private static string Json(EpubV2ImportedBlock b) => JsonSerializer.Serialize(b.Content);

    private static string? Text(EpubV2ImportedBlock b) => b.Content.GetValueOrDefault("text") as string;

    [Fact]
    public async Task A_poems_lines_are_a_verse_quote_with_line_breaks_and_its_title_has_no_tilde()
    {
        var result = await ImportAsync("""
            <article epub:type="z3998:poem" id="p1">
              <h2 epub:type="title">Written on the Day That Mr.&#160;Leigh Hunt Left Prison</h2>
              <p><span>What though, for showing truth to flatter’d state,</span><br/>
                 <span class="i1">Kind Hunt was shut in prison, yet has he,</span><br/>
                 <span>In his immortal spirit, been as free</span></p>
              <p><span>Second stanza, first line,</span><br/><span>and its second.</span></p>
            </article>
            """);

        var heading = result.Blocks.Single(b => b.Type == "heading");
        Text(heading).Should().Be("Written on the Day That Mr. Leigh Hunt Left Prison");
        var stanzas = result.Blocks.Where(b => b.Type == "blockquote").ToList();
        stanzas.Should().HaveCount(2);
        stanzas[0].Content["variant"].Should().Be("verse");
        Text(stanzas[0]).Should().Be("What though, for showing truth to flatter’d state,\nKind Hunt was shut in prison, yet has he,\nIn his immortal spirit, been as free");
        result.Blocks.Should().NotContain(b => Json(b).Contains("newline"));
    }

    [Fact]
    public async Task A_line_break_outside_a_poem_is_a_line_break_and_no_break_spaces_are_ties_only_between_characters()
    {
        var result = await ImportAsync("""
            <section epub:type="chapter">
              <p>From A First Course in Linear Algebra<br/>Version 2.30<br/>©&#160;2004.</p>
              <p>Part C&#160;&#160;Core, and &#160; a space.</p>
              <table><tr><td>&#160;</td><td>x</td></tr><tr><td>a</td><td>b</td></tr></table>
            </section>
            """);

        var paragraphs = result.Blocks.Where(b => b.Type == "paragraph").Select(Text).ToList();
        paragraphs[0].Should().Be("From A First Course in Linear Algebra\nVersion 2.30\n©~2004.");
        paragraphs[1].Should().Be("Part C~Core, and a space.", "two no-break spaces were ~~, which reads as strikethrough");
        Json(result.Blocks.Single(b => b.Type == "table")).Should().NotContain("~", "an empty cell's no-break space is no tie");
    }

    [Fact]
    public async Task The_books_own_contents_page_becomes_one_table_of_contents_block()
    {
        var result = await ImportAsync(
            """
            <section epub:type="frontmatter toc">
              <h1>Brief Contents</h1>
              <ol>
                <li><a href="c1.xhtml#etymology">Etymology</a></li>
                <li><a href="c1.xhtml#extracts">Extracts (<em>Supplied by a Sub-Sub-Librarian</em>)</a></li>
                <li><a href="c1.xhtml">Begin Reading <i>Moby-Dick</i></a></li>
                <li><a href="#detailed">Show detailed contents</a></li>
              </ol>
            </section>
            """,
            """
            <h1 id="etymology">Etymology</h1>
            <p>The pale Usher.</p>
            <h2>Part C Core</h2>
            <ul><li><a href="c2.xhtml">Chapter 1</a></li><li><a href="c2.xhtml#b">Chapter 2</a></li><li><a href="c2.xhtml#c">Chapter 3</a></li></ul>
            <ul><li>milk</li><li>eggs</li><li><a href="https://example.org">a site</a></li></ul>
            """);

        result.Blocks.Count(b => b.Type == "tableOfContents").Should().Be(1);
        result.Blocks.Should().NotContain(b => b.Type == "heading" && Text(b) == "Brief Contents");
        result.Blocks.Should().NotContain(b => Json(b).Contains("Show detailed contents"));
        result.Blocks.Should().Contain(b => b.Type == "heading" && Text(b) == "Part C Core", "a part's heading stays; its list of chapters goes");
        result.Blocks.Count(b => b.Type == "list").Should().Be(1, "an ordinary list stays a list");
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.CONTENTS_LIST");
    }

    [Fact]
    public async Task A_giant_paragraph_is_split_with_a_warning_so_the_editor_stays_quick()
    {
        var lines = Enumerable.Range(1, 400).Select(i => $"Theorem T{i} A statement about matrices number {i} and their rows ");
        var result = await ImportAsync($"<p>{string.Join("<br/>", lines)}</p>");

        var parts = result.Blocks.Where(b => b.Type == "paragraph").ToList();
        parts.Count.Should().BeGreaterThan(1);
        parts.Should().OnlyContain(b => Text(b)!.Length <= EpubV2BookWalker.MaxBlockChars);
        string.Join("\n", parts.Select(Text)).Replace("\n", "").Should().Be(string.Join("", lines.Select(l => l.Trim())));
        parts[0].Warnings.Should().Contain(w => w.Contains("was split into"));
    }

    [Fact]
    public async Task Nested_sections_with_MathML_read_as_headings_paragraphs_and_equations()
    {
        var result = await ImportAsync("""
            <section epub:type="chapter" id="SLE">
              <h1>Chapter SLE Systems of Linear Equations</h1>
              <section class="section" id="WILA">
                <h2>Section WILA What is Linear Algebra?</h2>
                <section class="subsection">
                  <h3>Subsection LA</h3>
                  <p>The subject <math xmlns="http://www.w3.org/1998/Math/MathML"><mi>x</mi><mo>+</mo><mn>1</mn></math> is linear.</p>
                  <div class="displaymath"><math xmlns="http://www.w3.org/1998/Math/MathML" display="block"><mi>a</mi><mo>=</mo><mi>b</mi></math></div>
                  <p>Another paragraph.</p>
                </section>
              </section>
            </section>
            """);

        result.Blocks.Where(b => b.Type == "heading").Select(Text).Should().Equal(
            "Chapter SLE Systems of Linear Equations", "Section WILA What is Linear Algebra?", "Subsection LA");
        result.Blocks.Count(b => b.Type == "paragraph").Should().Be(2);
        result.Blocks.Should().Contain(b => b.Type == "equation");
    }

    [Fact]
    public async Task A_table_that_only_lays_out_formulas_gives_equations()
    {
        // tex4ht's display maths: a one-cell table per formula (505 of them in the tester's book came in as tables).
        const string m = "<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mi>x</mi><mo>=</mo><mn>{0}</mn></math>";
        var result = await ImportAsync($"""
            <table class="equation"><tr><td>{string.Format(m, 1)}</td></tr></table>
            <table><tr><td>&#160;</td><td>{string.Format(m, 2)}</td></tr><tr><td>{string.Format(m, 3)}</td></tr></table>
            <table><tr><td>{string.Format(m, 4)}</td><td>words</td></tr></table>
            """);

        result.Blocks.Count(b => b.Type == "equation").Should().Be(3);
        result.Blocks.Count(b => b.Type == "table").Should().Be(1, "a table with words beside its formula stays a table");
    }

    [Fact]
    public void Splitting_keeps_every_character_and_cuts_at_lines_then_sentences()
    {
        var text = string.Join(" ", Enumerable.Range(1, 2000).Select(i => $"Sentence {i} ends here."));
        var parts = EpubV2BookWalker.SplitText(text, 6000);
        parts.Should().OnlyContain(p => p.Length <= 6000 && p.EndsWith('.'));
        string.Join(" ", parts).Should().Be(text);

        var maths = string.Join(" ", Enumerable.Range(1, 3000).Select(i => $"so $a_{{{i}}} + b = c$ holds"));
        EpubV2BookWalker.SplitText(maths, 6000).Should().OnlyContain(p => p.Count(c => c == '$') % 2 == 0, "never cut inside a formula");
    }

    /// <summary>A deliberately broken book (the tester's set of 13): no title or language, a path out of the book, encryption,
    /// files on the web, an empty picture without a description.</summary>
    private static byte[] BrokenBook()
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new System.Text.UTF8Encoding(false));
                w.Write(text);
            }
            Put("mimetype", "application/epub+zip");
            Put("META-INF/container.xml", """
                <?xml version="1.0"?>
                <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                  <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
                </container>
                """);
            Put("META-INF/encryption.xml", """<encryption xmlns="urn:oasis:names:tc:opendocument:xmlns:container"/>""");
            Put("OEBPS/content.opf", """
                <?xml version="1.0"?>
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="id">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:identifier id="id">x</dc:identifier></metadata>
                  <manifest>
                    <item id="c0" href="text/c0.xhtml" media-type="application/xhtml+xml"/>
                    <item id="css" href="https://example.org/style.css" media-type="text/css"/>
                    <item id="out" href="../../outside.css" media-type="text/css"/>
                    <item id="img" href="images/empty.png" media-type="image/png"/>
                  </manifest>
                  <spine><itemref idref="c0"/></spine>
                </package>
                """);
            Put("OEBPS/text/c0.xhtml", """
                <?xml version="1.0" encoding="utf-8"?>
                <html xmlns="http://www.w3.org/1999/xhtml"><head><title>c0</title></head><body>
                <p>Opening words.</p>
                <figure><img src="../images/empty.png"/><figcaption>An empty picture</figcaption></figure>
                <figure><img src="https://example.org/far.png" alt="far away"/><figcaption>On the web</figcaption></figure>
                <figure><img src="../../../../climb.png" alt="climbing"/><figcaption>Outside</figcaption></figure>
                </body></html>
                """);
            zip.CreateEntry("OEBPS/images/empty.png");
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task A_broken_book_imports_and_says_what_was_repaired()
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        var result = EpubV2Importer.Read(catalog, new MemoryStream(BrokenBook()));

        result.NotABook.Should().BeNull();
        var codes = result.Diagnostics.Select(d => d.Code).ToList();
        codes.Should().Contain(new[]
        {
            "EPUB.PATH_OUTSIDE_BOOK", "EPUB.ENCRYPTED_FILES", "EPUB.REMOTE_RESOURCES", "EPUB.EMPTY_IMAGE", "EPUB.NO_LANGUAGE",
            "EPUB.NO_TITLE", "EPUB.IMAGE_NO_ALT",
        });
        codes.Count(c => c == "EPUB.EMPTY_IMAGE").Should().Be(1, "one row per kind of repair");
        var empty = result.Blocks.First(b => b.Type == "figure");
        empty.Content.GetValueOrDefault("src").Should().BeNull("an empty picture is a placeholder, in the editor and every export");
        empty.Content["caption"].Should().Be("An empty picture");
    }

    [Fact]
    public async Task A_link_out_of_the_book_has_its_row_too()
    {
        // The tester's bad-path-traversal.epub (4 Dec 2026): imported with no row for its ../ reference. Here a link, which
        // the import keeps as text, and no picture.
        var result = await ImportAsync("<p>See <a href=\"../../../../../etc/passwd\">this file</a>.</p>");
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.PATH_OUTSIDE_BOOK");
        (await ImportAsync("<p>See <a href=\"c1.xhtml#x\">the next page</a>.</p>")).Diagnostics
            .Should().NotContain(d => d.Code == "EPUB.PATH_OUTSIDE_BOOK", "a link inside the book is no repair");
    }

    [Fact]
    public void A_zip_entry_named_out_of_the_book_counts()
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("OEBPS/text/c0.xhtml");
            zip.CreateEntry("../../evil.xhtml");
        }
        ms.Position = 0;
        using var read = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
        EpubV2Importer.OutsideReferences(read, new Lilia.Core.Security.ZipBudget(Lilia.Core.Security.ZipLimitsOptions.Default), Array.Empty<string>())
            .Should().Be(1);
    }
}

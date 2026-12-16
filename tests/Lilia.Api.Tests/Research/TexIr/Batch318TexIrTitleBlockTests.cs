using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Lilia.Research.TexIr;
using Xunit;

namespace Lilia.Api.Tests.Research.TexIr;

/// <summary>
/// Launch-bot #318 (8 Dec 2026), research only: the title-block proof of concept of a structured, zipped package for
/// LaTeX sources. The brief's pass conditions: every corpus file round-trips byte for byte (as text and through the
/// package), setting the title and adding an author change only title-block lines, and what can't be read safely
/// (user macros, \makeatletter internals, catcodes, conditionals, a file that isn't UTF-8) stays raw and refuses the
/// edit with a clear message. The corpus is src/Lilia.Research.TexIr/corpus; its report is REPORT.md beside it.
/// </summary>
public class Batch318TexIrTitleBlockTests
{
    private static readonly string CorpusDir = FindCorpus();

    public static TheoryData<string> CorpusFiles()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(CorpusDir, "*.tex").Order(StringComparer.Ordinal)) data.Add(Path.GetFileName(file));
        return data;
    }

    private static byte[] Corpus(string name) => File.ReadAllBytes(Path.Combine(CorpusDir, name));

    private static TexIrDocument Doc(string name) => TexIrDocument.FromBytes(Corpus(name));

    // ---- round trip ------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void Batch318_EveryCorpusFile_RoundTripsByteForByte_AsTextAndThroughThePackage(string name)
    {
        var bytes = Corpus(name);
        var document = TexIrDocument.FromBytes(bytes);

        document.ToBytes().Should().Equal(bytes);
        TexIrPackage.Read(TexIrPackage.Write(document)).ToBytes().Should().Equal(bytes);
    }

    [Fact]
    public void Batch318_TheCorpusHasAtLeastTwelveFiles()
    {
        CorpusFiles().Count.Should().BeGreaterThanOrEqualTo(12);
    }

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void Batch318_ThePackageIsDeterministic_AndLaidOutLikeOoxml(string name)
    {
        var document = Doc(name);
        var package = TexIrPackage.Write(document);

        TexIrPackage.Write(TexIrDocument.FromBytes(Corpus(name))).Should().Equal(package);
        using var zip = new ZipArchive(new MemoryStream(package));
        var entries = zip.Entries.Select(e => e.FullName).ToList();
        entries.Should().StartWith(["[Content_Types].xml", "_rels/.rels", "tex/document.xml"]);
        entries.Should().Contain("tex/_rels/document.xml.rels");
        entries.Should().Contain(document.IsOpaque ? "tex/source.bin" : "tex/title.xml");
    }

    [Fact]
    public void Batch318_RandomEditsOfTheCorpus_AlwaysRoundTrip_AndNeverThrow()
    {
        // Seeded, so a failure is reproducible. TeX's special characters, title words and characters XML can't hold.
        const string alphabet = "\\{}[]%$&#^_~ \t\n\r\f\0titleauthordatemaketitleandthanks@catcode é漢";
        var random = new Random(318);
        foreach (var file in Directory.GetFiles(CorpusDir, "*.tex"))
        {
            var source = TexIrDocument.FromBytes(File.ReadAllBytes(file)).Source;
            if (source.Length == 0) continue;
            for (var run = 0; run < 150; run++)
            {
                var text = new StringBuilder(source);
                for (var k = random.Next(1, 6); k > 0; k--)
                {
                    var at = random.Next(text.Length + 1);
                    if (random.Next(3) == 0 && at < text.Length) text.Remove(at, Math.Min(random.Next(1, 8), text.Length - at));
                    else text.Insert(at, alphabet[random.Next(alphabet.Length)]);
                }
                var mutated = text.ToString();
                var document = TexIrDocument.FromText(mutated);
                document.Serialize().Should().Be(mutated);
                TexIrPackage.Read(TexIrPackage.Write(document)).Serialize().Should().Be(mutated);
            }
        }
    }

    [Fact]
    public void Batch318_RandomBytes_AreKeptWhole_WhenTheyArentUtf8()
    {
        var random = new Random(3180);
        for (var run = 0; run < 200; run++)
        {
            var bytes = new byte[random.Next(0, 300)];
            random.NextBytes(bytes);
            var document = TexIrDocument.FromBytes(bytes);
            document.ToBytes().Should().Equal(bytes);
            TexIrPackage.Read(TexIrPackage.Write(document)).ToBytes().Should().Equal(bytes);
        }
    }

    // ---- what is read as structure ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("01-article.tex", "Sparse Recovery under Heavy-Tailed Noise", "Jane Doe|John Smith")]
    [InlineData("02-amsart.tex", "On the Cohomology of Certain Moduli Spaces", "Alice Martin|Bob Chen")]
    [InlineData("03-revtex.tex", @"Manuscript Title:\\with Forced Linebreak", "Ann Author|Second Author")]
    [InlineData("04-beamer.tex", "A Long Talk Title About Things", @"Jane Doe\inst{1}|Alan Roe\inst{2}")]
    [InlineData("05-report.tex", "A Thesis on Distributed Consensus", "María José García")]
    [InlineData("07-utf8.tex", "Études sur l'élasticité — 弹性研究 — دراسات في المرونة", "Zoë Lefèvre|李明|محمد العربي")]
    [InlineData("08-crlf-bom.tex", "Saved on Windows", "Wendy Windows")]
    [InlineData("09-comments.tex", @"Costs of 50\% Discounts in Retail", "Pat Example")]
    public void Batch318_TheTitleAndAuthors_AreReadAsStructure(string name, string title, string authors)
    {
        var document = Doc(name);

        document.Title.Should().Be(title);
        string.Join("|", document.Authors.Select(a => a.Name)).Should().Be(authors);
    }

    [Fact]
    public void Batch318_AnAuthorsThanksAndAffiliations_AreTheirOwnParts()
    {
        var jane = Doc("01-article.tex").Authors[0];

        jane.Thanks.Should().Equal(@"Corresponding author: \texttt{jane@example.org}");
        jane.Affiliations.Should().Equal("Department of Statistics", "University of Somewhere");
        Doc("06-maths.tex").Authors.Select(a => a.Name).Should().Equal("Émile Noether", "Grace Hopper");
    }

    [Fact]
    public void Batch318_ShortTitlesAndDates_AreRead()
    {
        Doc("02-amsart.tex").ShortTitle.Should().Be("Short running title");
        Doc("04-beamer.tex").ShortTitle.Should().Be("Short Talk");
        Doc("01-article.tex").Date.Should().Be(@"\today");
        Doc("02-amsart.tex").Date.Should().BeEmpty();
        Doc("05-report.tex").Date.Should().Be("3 March 2026");
    }

    [Fact]
    public void Batch318_CommentsAndVerbatim_AreNeverReadAsCommands()
    {
        var document = Doc("09-comments.tex");

        document.OfCommand("title").Should().ContainSingle();
        document.OfCommand("author").Should().ContainSingle();
        document.OfCommand("date").Should().ContainSingle();
    }

    [Fact]
    public void Batch318_TheMathsArrowIff_IsNotAConditional()
    {
        var document = TexIrDocument.FromText("$A \\iff B$\n\\title{T}\n\\begin{document}\\maketitle\\end{document}");

        document.Title.Should().Be("T");
        document.Findings.Should().BeEmpty();
    }

    [Fact]
    public void Batch318_NothingAfterEndDocument_IsRead()
    {
        var document = TexIrDocument.FromText("\\begin{document}\\end{document}\n\\title{After the end}");

        document.Elements.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\\title\n\n{Blank line}")]
    [InlineData("\\title{Unclosed")]
    [InlineData("\\title Bare")]
    public void Batch318_ATitleThatIsntABracedGroup_StaysRaw_AndRefusesTheEdit(string source)
    {
        var document = TexIrDocument.FromText(source + "\n\\begin{document}\\maketitle\\end{document}");

        document.OfCommand("title").Should().BeEmpty();
        document.Serialize().Should().StartWith(source);
        document.SetTitle("New").Refusal.Should().Contain("braced group");
    }

    // ---- edits -----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("01-article.tex")]
    [InlineData("02-amsart.tex")]
    [InlineData("03-revtex.tex")]
    [InlineData("04-beamer.tex")]
    [InlineData("05-report.tex")]
    [InlineData("06-maths.tex")]
    [InlineData("07-utf8.tex")]
    [InlineData("08-crlf-bom.tex")]
    [InlineData("09-comments.tex")]
    [InlineData("15-conditional.tex")]
    public void Batch318_SetTitle_ChangesOnlyTheTitleLine(string name)
    {
        var before = Doc(name);
        var result = before.SetTitle(CorpusReport.NewTitle);

        result.Ok.Should().BeTrue(result.Refusal);
        result.Document!.Title.Should().Be(CorpusReport.NewTitle);
        var diff = LineDiff.Between(before, result.Document);
        diff.TitleOnly.Should().BeTrue(diff.Describe());
        diff.AddedLines.Should().ContainSingle();
        result.Document.HasBom.Should().Be(before.HasBom);
        TexIrPackage.Read(TexIrPackage.Write(result.Document)).Title.Should().Be(CorpusReport.NewTitle);
    }

    [Theory]
    [InlineData("01-article.tex", false)]
    [InlineData("02-amsart.tex", true)]
    [InlineData("03-revtex.tex", true)]
    [InlineData("04-beamer.tex", false)]
    [InlineData("05-report.tex", false)]
    [InlineData("08-crlf-bom.tex", false)]
    public void Batch318_AddAuthor_ChangesOnlyTitleLines_TheWayTheClassDoesIt(string name, bool ownCommand)
    {
        var before = Doc(name);
        var result = before.AddAuthor(CorpusReport.NewAuthor, CorpusReport.NewAffiliation);

        result.Ok.Should().BeTrue(result.Refusal);
        var after = result.Document!;
        after.Authors[^1].Should().BeEquivalentTo(new { Name = CorpusReport.NewAuthor, Affiliations = new[] { CorpusReport.NewAffiliation } },
            o => o.ExcludingMissingMembers());
        after.Authors.Count.Should().Be(before.Authors.Count + 1);
        LineDiff.Between(before, after).TitleOnly.Should().BeTrue();
        if (ownCommand && before.OfCommand("author").Any())
        {
            after.OfCommand("author").Should().HaveCount(before.OfCommand("author").Count() + 1);
        }
    }

    [Fact]
    public void Batch318_AddAuthor_KeepsTheFilesLineEndings()
    {
        var after = Doc("08-crlf-bom.tex").AddAuthor("Ada Lovelace").Document!;

        after.Serialize().Replace("\r\n", "").Should().NotContain("\n");
        after.ToBytes().Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
    }

    [Theory]
    [InlineData("10-title-twice.tex", "title", "set 2 times")]
    [InlineData("12-no-title.tex", "title", "doesn't print a title block")]
    [InlineData("12-no-title.tex", "author", "doesn't print a title block")]
    [InlineData("11-newcommand.tex", "title", @"inside the definition of \settitle")]
    [InlineData("13-internals.tex", "title", @"\def\@title")]
    [InlineData("13-internals.tex", "author", @"\def\@author")]
    [InlineData("14-catcode.tex", "title", @"\catcode")]
    [InlineData("14-catcode.tex", "author", @"\catcode")]
    [InlineData("15-conditional.tex", "author", @"TeX conditional (\ifblind")]
    [InlineData("16-latin1.tex", "title", "not valid UTF-8")]
    [InlineData("16-latin1.tex", "author", "not valid UTF-8")]
    public void Batch318_WhatCantBeReadSafely_RefusesTheEdit_WithAClearMessage(string name, string command, string why)
    {
        var document = Doc(name);
        var result = command == "title" ? document.SetTitle("New") : document.AddAuthor("New Person");

        result.Ok.Should().BeFalse();
        result.Refusal.Should().Contain(why);
    }

    [Fact]
    public void Batch318_ACustomMaketitle_ThatNeverPrintsTheTitle_RefusesTitleEdits()
    {
        const string hardCoded = "\\renewcommand{\\maketitle}{\\begin{center}Fixed Title\\end{center}}\n\\title{T}\n\\begin{document}\\maketitle\\end{document}";
        const string printsIt = "\\renewcommand{\\maketitle}{\\begin{center}\\@title, \\@author, \\@date\\end{center}}\n\\title{T}\n\\begin{document}\\maketitle\\end{document}";

        TexIrDocument.FromText(hardCoded).SetTitle("New").Refusal.Should().Contain("doesn't print");
        TexIrDocument.FromText(printsIt).SetTitle("New").Ok.Should().BeTrue();
    }

    [Fact]
    public void Batch318_ANewTitle_IsNotAddedWhenTheFileReadsOtherFiles()
    {
        var document = TexIrDocument.FromText("\\input{front-matter}\n\\begin{document}\\maketitle\\end{document}");

        document.SetTitle("New").Refusal.Should().Contain("front-matter");
    }

    [Theory]
    [InlineData("Unbalanced {", "unclosed brace")]
    [InlineData("Closes }", "never opened")]
    [InlineData("50% off", "unescaped %")]
    [InlineData("Two\n\nParagraphs", "empty line")]
    [InlineData("\\def\\x{y}", "changes how the file is read")]
    [InlineData("   ", "empty")]
    public void Batch318_ANewValueThatWouldBreakTheFile_IsRefused(string value, string why)
    {
        Doc("01-article.tex").SetTitle(value).Refusal.Should().Contain(why);
    }

    [Fact]
    public void Batch318_AddAuthor_TakesOnePersonAtATime()
    {
        Doc("01-article.tex").AddAuthor("A \\and B").Refusal.Should().Contain("one person at a time");
    }

    // ---- the package as an interchange format ----------------------------------------------------------------------

    [Fact]
    public void Batch318_AToolThatEditsTitleXml_ChangesTheTitle_AndOnlyTheTitle()
    {
        var original = Doc("01-article.tex");
        var package = RewriteEntry(TexIrPackage.Write(original), "tex/title.xml",
            xml => xml.Replace("Sparse Recovery under Heavy-Tailed Noise", "Edited Through the Package"));

        var edited = TexIrPackage.Read(package);

        edited.Title.Should().Be("Edited Through the Package");
        LineDiff.Between(original, edited).TitleOnly.Should().BeTrue();
    }

    [Fact]
    public void Batch318_APackageThatContradictsItsOwnText_IsRefused()
    {
        var package = RewriteEntry(TexIrPackage.Write(Doc("01-article.tex")), "tex/title.xml",
            xml => xml.Replace("command=\"title\"", "command=\"date\""));

        var read = () => TexIrPackage.Read(package);

        read.Should().Throw<InvalidDataException>().WithMessage("*doesn't match*");
    }

    [Fact]
    public void Batch318_TextXmlCantHold_IsStoredAsBase64_AndComesBackExact()
    {
        const string source = "\\title{Form\ffeed}\n\0raw NUL\r\n\\begin{document}\\maketitle\\end{document}";
        var document = TexIrDocument.FromText(source);

        var package = TexIrPackage.Write(document);

        TexIrPackage.Read(package).Serialize().Should().Be(source);
        ReadEntry(package, "tex/document.xml").Should().Contain("enc=\"base64\"");
    }

    private static string ReadEntry(byte[] package, string path)
    {
        using var zip = new ZipArchive(new MemoryStream(package));
        using var reader = new StreamReader(zip.GetEntry(path)!.Open());
        return reader.ReadToEnd();
    }

    private static byte[] RewriteEntry(byte[] package, string path, Func<string, string> change)
    {
        var stream = new MemoryStream();
        stream.Write(package);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry(path)!;
            string xml;
            using (var reader = new StreamReader(entry.Open())) xml = reader.ReadToEnd();
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
            writer.Write(change(xml));
        }
        return stream.ToArray();
    }

    private static string FindCorpus()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var corpus = Path.Combine(dir.FullName, "src", "Lilia.Research.TexIr", "corpus");
            if (Directory.Exists(corpus)) return corpus;
        }
        throw new DirectoryNotFoundException("src/Lilia.Research.TexIr/corpus not found above the test output.");
    }

    // ---- real-file findings (8 Dec 2026: the 199 fixtures and the 462 launch-bot repros) ----------------------------

    [Fact]
    public void Batch318_ProvidecommandOfAKernelCommand_ChangesNothing_SoItDoesntBlock()
    {
        // Lilia's own exports carry this line; LaTeX defines \thanks before \documentclass, so it does nothing.
        const string provided = "\\documentclass{article}\n\\providecommand{\\thanks}[1]{\\footnote{#1}}\n\\title{T}\n\\author{A}\n\\begin{document}\\maketitle\\end{document}";
        var document = TexIrDocument.FromText(provided);

        document.Findings.Should().ContainSingle(f => f.Code == "provide-noop").Which.IsBlocking.Should().BeFalse();
        document.AddAuthor("Ada Lovelace").Ok.Should().BeTrue();
        TexIrDocument.FromText(provided.Replace("providecommand", "renewcommand")).AddAuthor("Ada Lovelace")
            .Refusal.Should().Contain("redefines \\thanks");
    }

    [Theory]
    [InlineData("\\documentclass{letter}\n\\address{1 Main Street}\n\\begin{document}\n\\begin{letter}{X}\\opening{Dear X,}\\end{letter}\n\\end{document}")]
    [InlineData("\\documentclass{article}\n\\title{A Title Nothing Prints}\n\\begin{document}\nBody.\n\\end{document}")]
    [InlineData("\\documentclass{article}\n\\begin{document}\nBody.\n\\end{document}")]
    public void Batch318_WhenNothingPrintsTheTitleBlock_BothEditsAreRefused_RatherThanDoneInvisibly(string source)
    {
        var document = TexIrDocument.FromText(source);

        document.SetTitle("New").Refusal.Should().Contain("doesn't print a title block");
        document.AddAuthor("New Person").Refusal.Should().Contain("doesn't print a title block");
    }

    // Zayd's review (8 Dec): \titlepage prints the title block in beamer only. In article it opens the titlepage
    // environment, so a hand-made title page doesn't print \title and a new title would change nothing.
    [Fact]
    public void Batch318_Titlepage_PrintsTheTitleInBeamerOnly()
    {
        var article = TexIrDocument.FromText(
            "\\documentclass{article}\n\\title{T}\n\\author{A}\n\\begin{document}\n\\titlepage\n\\centering My own page\n\\endtitlepage\nBody.\n\\end{document}");
        article.Elements.Should().NotContain(e => e.Command == "titlepage");
        article.SetTitle("New").Refusal.Should().Contain("doesn't print a title block");
        article.AddAuthor("Ada Lovelace").Refusal.Should().Contain("doesn't print a title block");

        var beamer = TexIrDocument.FromText(
            "\\documentclass{beamer}\n\\title{T}\n\\author{A}\n\\begin{document}\n\\begin{frame}\n\\titlepage\n\\end{frame}\n\\end{document}");
        beamer.Elements.Should().Contain(e => e.Command == "titlepage");
        beamer.SetTitle("New").Ok.Should().BeTrue();
    }

    // \address is an affiliation in the AMS classes, REVTeX and elsarticle, and the sender's address in letter.
    [Theory]
    [InlineData("letter", false)]
    [InlineData("article", false)]
    [InlineData("amsart", true)]
    [InlineData("revtex4-2", true)]
    [InlineData("elsarticle", true)]
    public void Batch318_AddressAndCurraddr_AreTitleStructure_OnlyWhereTheyMeanAnAffiliation(string cls, bool structure)
    {
        var document = TexIrDocument.FromText(
            $"\\documentclass{{{cls}}}\n\\address{{1 Main Street}}\n\\curraddr{{2 Side Street}}\n\\begin{{document}}\nBody.\n\\end{{document}}");

        document.Elements.Any(e => e.Command is "address" or "curraddr").Should().Be(structure);
        document.Serialize().Should().Be(
            $"\\documentclass{{{cls}}}\n\\address{{1 Main Street}}\n\\curraddr{{2 Side Street}}\n\\begin{{document}}\nBody.\n\\end{{document}}");
    }

    [Fact]
    public void Batch318_ClassesThatPrintTheTitleThemselves_AreEditable()
    {
        var elsevier = TexIrDocument.FromText(
            "\\documentclass{elsarticle}\n\\begin{document}\n\\begin{frontmatter}\n\\title{T}\n\\author{A}\n\\affiliation{U}\n\\end{frontmatter}\nBody.\n\\end{document}");
        var title = elsevier.SetTitle("New");
        var author = elsevier.AddAuthor("Ada Lovelace", "Analytical Engine Society");
        title.Ok.Should().BeTrue(title.Refusal);
        author.Ok.Should().BeTrue(author.Refusal);
        LineDiff.Between(elsevier, author.Document!).TitleOnly.Should().BeTrue();

        // moderncv prints \title at \makecvtitle; its people are \name, so a new \author would print nowhere.
        var cv = TexIrDocument.FromText("\\documentclass{moderncv}\n\\name{Jane}{Doe}\n\\title{Engineer}\n\\begin{document}\n\\makecvtitle\n\\end{document}");
        cv.SetTitle("Senior Engineer").Ok.Should().BeTrue();
        cv.AddAuthor("Ada Lovelace").Refusal.Should().Contain("doesn't print a title block");
    }

    [Fact]
    public void Batch318_BeginDocumentOnTheFirstLine_TakesNewLinesAboveIt_WithoutTouchingIt()
    {
        // A body-only export: \begin{document} at offset 0 used to get the new \author glued onto its line.
        var document = TexIrDocument.FromText("\\begin{document}\n\\maketitle\nBody.\n\\end{document}");

        var title = document.SetTitle("New");
        var author = document.AddAuthor("Ada Lovelace");
        title.Ok.Should().BeTrue(title.Refusal);
        author.Ok.Should().BeTrue(author.Refusal);
        LineDiff.Between(document, title.Document!).TitleOnly.Should().BeTrue();
        LineDiff.Between(document, author.Document!).TitleOnly.Should().BeTrue();
        author.Document!.Serialize().Should().StartWith("\\author{Ada Lovelace}\n\\begin{document}\n");
    }

    [Fact]
    public void Batch318_BeginDocumentSharingItsLine_IsRefused_RatherThanSplit()
    {
        // Seen in an Overleaf repro: \documentclass and the whole document on one line.
        var document = TexIrDocument.FromText("\\documentclass{article}\\begin{document}\\maketitle Body.\\end{document}");

        document.SetTitle("New").Refusal.Should().Contain("shares its line");
        document.AddAuthor("New Person").Refusal.Should().Contain("shares its line");
    }

    [Fact]
    public void Batch318_Acmart_TakesOneAuthorPerCommand_AndOnlyAnAffiliationItCanCompile()
    {
        var acm = TexIrDocument.FromText(
            "\\documentclass[sigconf]{acmart}\n\\title{T}\n\\author{Jane Doe}\n\\affiliation{\\institution{U}\\country{USA}}\n\\begin{document}\n\\maketitle\n\\end{document}");

        acm.AddAuthor("Ada Lovelace", "Analytical Engine Society").Refusal.Should().Contain("\\country");
        var structured = acm.AddAuthor("Ada Lovelace", "\\institution{Analytical Engine Society}\\country{UK}");
        structured.Ok.Should().BeTrue(structured.Refusal);
        structured.Document!.OfCommand("author").Should().HaveCount(2);
        structured.Document.Serialize().Should().Contain("\\author{Ada Lovelace}\n\\affiliation{\\institution{Analytical Engine Society}\\country{UK}}");
        var bare = acm.AddAuthor("Ada Lovelace");
        bare.Ok.Should().BeTrue(bare.Refusal);
        bare.Document!.OfCommand("author").Should().HaveCount(2);
    }
}

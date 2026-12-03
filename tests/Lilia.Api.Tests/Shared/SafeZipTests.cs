using System.IO.Compression;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Core.Security;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static Lilia.Api.Tests.Shared.ZipBombs;

namespace Lilia.Api.Tests.Shared;

/// <summary>
/// Uploaded archives are read within ZipLimitsOptions: a zip bomb is refused
/// with UnsafeZipException (a 400 upstream), and a real file still reads.
/// </summary>
public class SafeZipTests
{
    private static EpubService Service() => new(NullLogger<EpubService>.Instance);

    [Fact]
    public async Task An_epub_whose_chapter_declares_60_MB_is_refused()
    {
        var bomb = Epub(60 * MB);
        bomb.Length.Should().BeLessThan((int)MB, "a bomb weighs little");
        var act = () => Service().ImportAsync(new MemoryStream(bomb));
        await act.Should().ThrowAsync<UnsafeZipException>();
    }

    [Fact]
    public async Task An_epub_whose_headers_lie_about_size_reads_no_more_than_declared()
    {
        // The chapter declares 1 KB and holds 60 MB. .NET stops at the declared
        // size, so the lie gets the author a 1 KB (broken) chapter, not 60 MB in
        // memory: the declared sizes CheckHeaders checks are what bound a read.
        var liar = LieAboutSize(Epub(60 * MB), "OEBPS/chapter.xhtml", 1024);
        // The reading thread's allocations, not the process's: the whole process's count took in the tests running beside it,
        // and CI's full run once measured 21.3 MB here while the import itself stayed small (19 Nov 2026). A MemoryStream
        // never suspends, so the import finishes on this thread; that is asserted, or allocations elsewhere would go uncounted.
        var (finishedHere, allocated) = await Task.Run(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var import = Service().ImportAsync(new MemoryStream(liar));
            var done = import.IsCompleted;
            import.GetAwaiter().GetResult();
            return (done, GC.GetAllocatedBytesForCurrentThread() - before);
        });
        finishedHere.Should().BeTrue("the import ran on this thread, so its allocations are all counted");
        allocated.Should().BeLessThan(20 * MB);
    }

    [Fact]
    public void The_bounded_stream_stops_a_source_that_keeps_decompressing()
    {
        // The second layer, if a runtime or library ever stops truncating:
        // a stream that really yields 60 MB is cut off at the entry limit.
        var budget = new ZipBudget(ZipLimitsOptions.Default);
        using var s = SafeZip.Bound(new EndlessSpaces(60 * MB), "chapter.xhtml", budget);
        var act = () => { var buf = new byte[65536]; while (s.Read(buf, 0, buf.Length) > 0) { } };
        act.Should().Throw<UnsafeZipException>().WithMessage("*decompressed past*");
    }

    [Fact]
    public void The_archive_budget_stops_many_entries_that_are_each_within_the_limit()
    {
        var budget = new ZipBudget(new ZipLimitsOptions { MaxEntryBytes = 2 * MB, MaxTotalBytes = 3 * MB });
        var buf = new byte[65536];
        var act = () =>
        {
            for (var i = 0; i < 3; i++)
            {
                using var s = SafeZip.Bound(new EndlessSpaces((long)(1.5 * MB)), $"part{i}", budget);
                while (s.Read(buf, 0, buf.Length) > 0) { }
            }
        };
        act.Should().Throw<UnsafeZipException>().WithMessage("*in total*");
    }

    [Fact]
    public async Task A_real_exported_book_still_imports()
    {
        var epub = Service();
        var book = await epub.ExportAsync(
            [new Lilia.Core.Entities.Block { Type = "paragraph", Content = System.Text.Json.JsonDocument.Parse("{\"text\":\"The tide came in.\"}") }],
            new Lilia.Core.Models.Epub.EpubExportOptions(Title: "Harbour"));
        var (metadata, blocks, _) = await epub.ImportAsync(new MemoryStream(book));
        metadata.Title.Should().Be("Harbour");
        blocks.Should().NotBeEmpty();
    }

    [Fact]
    public void Too_many_entries_are_refused_saying_how_many_and_the_limit()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            for (var i = 0; i < 20_001; i++) zip.CreateEntry($"f{i}.txt");
        ms.Position = 0;
        using var read = new ZipArchive(ms, ZipArchiveMode.Read);
        var act = () => SafeZip.CheckHeaders(read);
        act.Should().Throw<UnsafeZipException>().WithMessage("*20001 entries*")
            .Which.ForBook.Should().Be("This book is too large to read: it holds 20,001 files; Lilia reads up to 20,000.");
    }

    /// <summary>
    /// The tester's book (3 Dec 2026): 12.6 MB, 2,273 SVG maths pictures, refused as "too large or malformed" because
    /// the entry limit was 2,000. A synthetic book of the same shape (2,300 small SVGs, about 13 MB) is within every
    /// limit now, and reads.
    /// </summary>
    [Fact]
    public async Task A_maths_book_with_2300_svg_pictures_and_13_MB_is_within_the_limits_and_reads()
    {
        var book = MathsBook(2_300);
        book.Length.Should().BeGreaterThan(12 * (int)MB, "the size of the tester's book");
        using (var zip = new ZipArchive(new MemoryStream(book), ZipArchiveMode.Read))
        {
            zip.Entries.Count.Should().BeGreaterThan(2_300);
            SafeZip.CheckHeaders(zip); // throws past a limit
        }
        SafeZip.Verify(new MemoryStream(book)); // every byte read through the counters
        var (_, blocks, _) = await Service().ImportAsync(new MemoryStream(book));
        blocks.Should().NotBeEmpty();
    }

    [Fact]
    public void Each_limit_says_which_it_is_and_by_how_much()
    {
        var limits = new ZipLimitsOptions { MaxEntryBytes = 2 * MB, MaxTotalBytes = 3 * MB, MaxCompressionRatio = 10_000 };
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            for (var i = 0; i < 3; i++) PutPadded(zip, $"part{i}.xml", (long)(1.5 * MB));
        ms.Position = 0;
        var total = () => SafeZip.Verify(ms, limits);
        total.Should().Throw<UnsafeZipException>().Which.ForFile.Should().Be("This file is too large to read: it unpacks to 4.5 MB; Lilia reads up to 3 MB unpacked.");

        ms.Position = 0;
        var one = () => SafeZip.Verify(ms, new ZipLimitsOptions { MaxEntryBytes = 1 * MB, MaxTotalBytes = 100 * MB, MaxCompressionRatio = 10_000 });
        one.Should().Throw<UnsafeZipException>().Which.ForBook.Should().Be("This book is too large to read: one file inside it, part0.xml, unpacks to 1.5 MB; Lilia reads files of up to 1 MB.");

        using var bomb = new MemoryStream();
        using (var zip = new ZipArchive(bomb, ZipArchiveMode.Create, leaveOpen: true)) PutPadded(zip, "padding.xml", 10 * MB);
        bomb.Position = 0;
        var ratio = () => SafeZip.Verify(bomb);
        ratio.Should().Throw<UnsafeZipException>().Which.Reason.Should().StartWith("one file inside it, padding.xml, is packed").And.Contain("zip bomb");
    }

    [Theory]
    [InlineData("End of Central Directory record could not be found.", "cut short")]
    [InlineData("A local file header is corrupt.", "one of the files inside it is damaged")]
    [InlineData("Number of entries expected in End Of Central Directory does not correspond to number of entries in Central Directory.", "cut short")]
    [InlineData("Something else.", "Something else")]
    public void A_damaged_archive_is_described_in_plain_words(string readerMessage, string expected) =>
        UnsafeZipException.Damaged(new InvalidDataException(readerMessage)).Should().Contain(expected);

    /// <summary>A book of <paramref name="pictures"/> SVG formulas (about 15 KB each, path data that packs about 2.5:1), 77 to a chapter.</summary>
    internal static byte[] MathsBook(int pictures)
    {
        var rng = new Random(42);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string name, string text, CompressionLevel level = CompressionLevel.Optimal)
            {
                using var w = new StreamWriter(zip.CreateEntry(name, level).Open());
                w.Write(text);
            }
            Put("mimetype", "application/epub+zip", CompressionLevel.NoCompression);
            Put("META-INF/container.xml", "<?xml version=\"1.0\"?><container version=\"1.0\" xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\"><rootfiles><rootfile full-path=\"OEBPS/content.opf\" media-type=\"application/oebps-package+xml\"/></rootfiles></container>");
            var chapters = (pictures + 76) / 77;
            var manifest = new System.Text.StringBuilder();
            var spine = new System.Text.StringBuilder();
            for (var c = 0; c < chapters; c++)
            {
                var page = new System.Text.StringBuilder($"<?xml version=\"1.0\" encoding=\"utf-8\"?><html xmlns=\"http://www.w3.org/1999/xhtml\"><head><title>Chapter {c + 1}</title></head><body><h1>Chapter {c + 1}</h1>");
                for (var k = c * 77; k < Math.Min(pictures, (c + 1) * 77); k++)
                {
                    page.Append($"<p>Since <img src=\"images/eq{k}.svg\" alt=\"y = x^{k}\" class=\"math\"/> we have the next step.</p>");
                    var path = new System.Text.StringBuilder();
                    for (var n = 0; n < 2_600; n++) path.Append(rng.Next(0, 99_999)).Append(' ');
                    Put($"OEBPS/images/eq{k}.svg", $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40pt\" height=\"12pt\" viewBox=\"0 0 40 12\"><path d=\"M {path}Z\"/></svg>");
                    manifest.Append($"<item id=\"eq{k}\" href=\"images/eq{k}.svg\" media-type=\"image/svg+xml\"/>");
                }
                Put($"OEBPS/ch{c}.xhtml", page.Append("</body></html>").ToString());
                manifest.Append($"<item id=\"ch{c}\" href=\"ch{c}.xhtml\" media-type=\"application/xhtml+xml\"/>");
                spine.Append($"<itemref idref=\"ch{c}\"/>");
            }
            Put("OEBPS/content.opf", $"<?xml version=\"1.0\"?><package xmlns=\"http://www.idpf.org/2007/opf\" version=\"3.0\" unique-identifier=\"id\"><metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:identifier id=\"id\">urn:uuid:00000000-0000-0000-0000-000000000001</dc:identifier><dc:title>A Maths Book</dc:title><dc:language>en</dc:language></metadata><manifest>{manifest}</manifest><spine>{spine}</spine></package>");
        }
        return ms.ToArray();
    }

    [Fact]
    public void A_total_over_the_limit_is_refused_even_when_each_entry_is_within_it()
    {
        var limits = new ZipLimitsOptions { MaxEntryBytes = 2 * MB, MaxTotalBytes = 3 * MB, MaxCompressionRatio = 10_000 };
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            for (var i = 0; i < 3; i++) PutPadded(zip, $"part{i}.xml", (long)(1.5 * MB));
        ms.Position = 0;
        var act = () => SafeZip.Verify(ms, limits);
        act.Should().Throw<UnsafeZipException>().WithMessage("*in total*");
    }

    [Fact]
    public void An_entry_that_compresses_1000_to_1_is_refused()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            PutPadded(zip, "padding.xml", 10 * MB);
        ms.Position = 0;
        var act = () => SafeZip.Verify(ms);
        act.Should().Throw<UnsafeZipException>().WithMessage("*compresses*");
    }

    [Fact]
    public void A_latex_project_with_a_bomb_file_is_refused_and_a_big_honest_one_is_skipped()
    {
        var extractor = new LatexProjectExtractor();

        // Over the 5 MB per-file cap: skipped with a notice, as before.
        var big = extractor.Extract(LatexProject("figures/huge.eps", 6 * MB));
        big.Notices.Should().Contain(n => n.Contains("huge.eps"));

        // Under the cap but 4 MB of padding compressing ~1000:1: refused.
        var act = () => extractor.Extract(LatexProject("figures/bomb.eps", 4 * MB));
        act.Should().Throw<UnsafeZipException>().WithMessage("*compresses*");
    }

    [Fact]
    public async Task A_docx_bomb_fails_the_import_with_the_plain_message()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bomb-{Guid.NewGuid():N}.docx");
        await File.WriteAllBytesAsync(path, Docx(60 * MB));
        try
        {
            var result = await new DocxImportService().ImportAsync(path);
            result.Success.Should().BeFalse();
            result.ErrorMessage.Should().StartWith(UnsafeZipException.UserMessage + ": ").And.Contain("unpacks to 60 MB");
        }
        finally { File.Delete(path); }
    }

    /// <summary>A read-only stream of spaces, like an entry that keeps decompressing.</summary>
    private sealed class EndlessSpaces(long length) : Stream
    {
        private long _pos;
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _pos);
            if (n <= 0) return 0;
            buffer.AsSpan(offset, n).Fill((byte)' ');
            _pos += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

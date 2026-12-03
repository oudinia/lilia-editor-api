using System.IO.Compression;

namespace Lilia.Core.Security;

/// <summary>
/// Limits for reading a zip someone uploaded — an .epub, a .docx, a LaTeX
/// project. Generous for real files; a "zip bomb" (a small upload whose
/// entries decompress to gigabytes) runs into them long before memory does.
/// Bound from configuration section <c>ZipLimits</c>.
/// </summary>
public sealed class ZipLimitsOptions
{
    public const string Section = "ZipLimits";

    /// <summary>
    /// Most entries an archive may hold. 20,000 since 3 Dec 2026 (2,000 before): a maths book with each formula as an
    /// SVG picture (the tester's 12.6 MB book had 2,273) went past 2,000 and was refused. Entries are cheap to list; a
    /// bomb is stopped by the byte limits and the ratio, which are unchanged.
    /// </summary>
    public int MaxEntries { get; set; } = 20_000;

    /// <summary>Most bytes one entry may decompress to.</summary>
    public long MaxEntryBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>Most bytes all entries together may decompress to.</summary>
    public long MaxTotalBytes { get; set; } = 300L * 1024 * 1024;

    /// <summary>
    /// Highest uncompressed/compressed ratio allowed for an entry bigger than
    /// <see cref="RatioFloorBytes"/>. Book text and Word XML compress 3–20×; a
    /// bomb of zeros compresses about 1,000×.
    /// </summary>
    public double MaxCompressionRatio { get; set; } = 100;

    /// <summary>Entries smaller than this are not ratio-checked (tiny files compress wildly).</summary>
    public long RatioFloorBytes { get; set; } = 1L * 1024 * 1024;

    /// <summary>
    /// The limits in force. Program binds the <see cref="Section"/> config
    /// onto this instance at startup, so code without DI (the import
    /// library's parsers) reads the same values as injected services.
    /// </summary>
    public static ZipLimitsOptions Default { get; } = new();

    /// <summary>A copy with a smaller per-entry cap (e.g. a LaTeX project's 5 MB per file).</summary>
    public ZipLimitsOptions WithMaxEntryBytes(long maxEntryBytes) => new()
    {
        MaxEntries = MaxEntries,
        MaxEntryBytes = Math.Min(MaxEntryBytes, maxEntryBytes),
        MaxTotalBytes = MaxTotalBytes,
        MaxCompressionRatio = MaxCompressionRatio,
        RatioFloorBytes = RatioFloorBytes,
    };
}

/// <summary>
/// An uploaded archive broke a <see cref="ZipLimitsOptions"/> limit. Callers
/// answer it as bad input (400) with <see cref="ForFile"/> or <see cref="ForBook"/>;
/// the detail (which limit, which entry, in bytes) is the exception's message, for the log.
///
/// <para>Since 3 Dec 2026 the author is told which limit and by how much (the
/// tester's 12.6 MB book with 2,273 pictures got "too large or malformed" and
/// couldn't tell which, nor what to do).</para>
/// </summary>
public sealed class UnsafeZipException(string detail, string? reason = null) : Exception(detail)
{
    /// <summary>The start of every message: a test or a caller can still recognise it.</summary>
    public const string UserMessage = "This file is too large to read";

    /// <summary>The same, for an .epub.</summary>
    public const string BookMessage = "This book is too large to read";

    /// <summary>Which limit, in plain words with the numbers ("it holds 25,000 files; Lilia reads up to 20,000").</summary>
    public string Reason { get; } = reason ?? "it is past one of the limits Lilia reads archives within";

    public string ForFile => $"{UserMessage}: {Reason}.";
    public string ForBook => $"{BookMessage}: {Reason}.";

    /// <summary>A size in plain words: 1.2 MB, 300 MB, 512 KB.</summary>
    public static string Size(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1024.0 / 1024.0).ToString(bytes >= 10 * 1024 * 1024 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB"
        : Math.Max(1, bytes / 1024).ToString(System.Globalization.CultureInfo.InvariantCulture) + " KB";

    /// <summary>
    /// A damaged archive (an <see cref="InvalidDataException"/> from the zip reader) in plain words, for "isn't
    /// readable: …" (3 Dec 2026): what is wrong, not the reader's own sentence.
    /// </summary>
    public static string Damaged(Exception ex)
    {
        var m = ex.Message;
        if (m.Contains("End of Central Directory", StringComparison.OrdinalIgnoreCase))
            return "it isn't a complete zip file (an EPUB, a Word file or a project is a zip): the end of its index is missing, so it was probably cut short while being uploaded or downloaded";
        if (m.Contains("Central Directory", StringComparison.OrdinalIgnoreCase))
            return "its zip index is damaged (the list of the files inside doesn't match the files)";
        if (m.Contains("local file header", StringComparison.OrdinalIgnoreCase) || m.Contains("corrupt", StringComparison.OrdinalIgnoreCase))
            return "one of the files inside it is damaged";
        if (m.Contains("compression method", StringComparison.OrdinalIgnoreCase))
            return "a file inside it is compressed in a way zip readers don't support";
        if (m.Contains("encrypt", StringComparison.OrdinalIgnoreCase) || m.Contains("password", StringComparison.OrdinalIgnoreCase))
            return "it is protected with a password or encryption";
        return m.TrimEnd('.');
    }
}

/// <summary>
/// Reads uploaded zips within <see cref="ZipLimitsOptions"/>: what the
/// central directory declares is checked up front (entry count, sizes,
/// compression ratio), and every entry is read through a stream that counts
/// what it actually decompresses.
/// </summary>
public static class SafeZip
{
    /// <summary>Check what the archive declares: entry count, sizes, ratios.</summary>
    public static void CheckHeaders(ZipArchive zip, ZipLimitsOptions? limits = null)
    {
        limits ??= ZipLimitsOptions.Default;
        CheckEntryCount(zip, limits);
        long total = 0;
        foreach (var e in zip.Entries)
        {
            if (e.Length > limits.MaxEntryBytes)
                throw new UnsafeZipException($"{e.FullName} declares {e.Length} bytes (limit {limits.MaxEntryBytes}).",
                    $"one file inside it, {e.FullName}, unpacks to {UnsafeZipException.Size(e.Length)}; Lilia reads files of up to {UnsafeZipException.Size(limits.MaxEntryBytes)}");
            total += e.Length;
            if (total > limits.MaxTotalBytes)
            {
                var all = zip.Entries.Sum(x => x.Length);
                throw new UnsafeZipException($"entries declare over {limits.MaxTotalBytes} bytes in total.",
                    $"it unpacks to {UnsafeZipException.Size(all)}; Lilia reads up to {UnsafeZipException.Size(limits.MaxTotalBytes)} unpacked");
            }
            CheckRatio(e, limits);
        }
    }

    public static void CheckEntryCount(ZipArchive zip, ZipLimitsOptions limits)
    {
        if (zip.Entries.Count > limits.MaxEntries)
            throw new UnsafeZipException($"{zip.Entries.Count} entries (limit {limits.MaxEntries}).",
                $"it holds {zip.Entries.Count:N0} files; Lilia reads up to {limits.MaxEntries:N0}");
    }

    public static void CheckRatio(ZipArchiveEntry e, ZipLimitsOptions limits)
    {
        if (e.Length > limits.RatioFloorBytes && e.CompressedLength > 0
            && (double)e.Length / e.CompressedLength > limits.MaxCompressionRatio)
            throw new UnsafeZipException($"{e.FullName} compresses {e.Length / e.CompressedLength}:1 (limit {limits.MaxCompressionRatio}:1).",
                $"one file inside it, {e.FullName}, is packed {e.Length / e.CompressedLength:N0} to 1 (real files pack at most about {limits.MaxCompressionRatio:N0} to 1; more is how a \"zip bomb\" fills a server)");
    }

    /// <summary>
    /// Open an entry through a stream that stops at the per-entry limit and
    /// charges what it reads to <paramref name="budget"/>, the archive's total.
    /// </summary>
    /// <remarks>
    /// Defence in depth. .NET 10's entry streams already stop at the size the
    /// headers declare (a header claiming 1 KB yields 1 KB), so the declared
    /// sizes <see cref="CheckHeaders"/> checks are what bound a read today;
    /// this keeps holding if a runtime or library stops truncating.
    /// </remarks>
    /// <summary>
    /// Refuses a file whose bytes don't match the CRC-32 the zip recorded for it (launch-bot #221, 23 Nov 2026: a PNG sent
    /// through the connector arrived with 2 bytes changed, and was stored and printed half black). A zip sent as base64 can
    /// lose a character on the way; the checksum catches it, so a damaged project is refused instead of stored.
    /// </summary>
    public static void CheckCrc(ZipArchiveEntry entry, ReadOnlySpan<byte> bytes)
    {
        if (Crc32(bytes) != entry.Crc32)
            throw new InvalidDataException(
                $"The project's file {entry.FullName} arrived damaged (it doesn't match the zip's checksum). Nothing was imported: send the zip again.");
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    /// <summary>The zip format's CRC-32 (IEEE 802.3), as <see cref="ZipArchiveEntry.Crc32"/> holds it.</summary>
    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    public static Stream OpenBounded(ZipArchiveEntry entry, ZipBudget budget) =>
        Bound(entry.Open(), entry.FullName, budget);

    /// <summary>Wrap any decompressing stream in the entry and archive counters.</summary>
    public static Stream Bound(Stream inner, string name, ZipBudget budget) =>
        new BoundedReadStream(inner, name, budget);

    /// <summary>
    /// Read a whole archive through the counters without keeping anything —
    /// for handing a package to a library (the OpenXML SDK) that decompresses
    /// it itself. Leaves <paramref name="archive"/> at position 0.
    /// </summary>
    public static void Verify(Stream archive, ZipLimitsOptions? limits = null)
    {
        limits ??= ZipLimitsOptions.Default;
        var start = archive.CanSeek ? archive.Position : 0;
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
        {
            CheckHeaders(zip, limits);
            var budget = new ZipBudget(limits);
            var sink = new byte[81_920];
            foreach (var e in zip.Entries)
            {
                using var s = OpenBounded(e, budget);
                while (s.Read(sink, 0, sink.Length) > 0) { }
            }
        }
        if (archive.CanSeek) archive.Position = start;
    }

    /// <inheritdoc cref="Verify(Stream, ZipLimitsOptions?)"/>
    public static void VerifyFile(string path, ZipLimitsOptions? limits = null)
    {
        using var fs = File.OpenRead(path);
        Verify(fs, limits);
    }
}

/// <summary>What one archive may still decompress, shared by its entries.</summary>
public sealed class ZipBudget(ZipLimitsOptions limits)
{
    public ZipLimitsOptions Limits { get; } = limits;
    public long Used { get; private set; }

    internal void Charge(long bytes, string entryName)
    {
        Used += bytes;
        if (Used > Limits.MaxTotalBytes)
            throw new UnsafeZipException($"decompressed past {Limits.MaxTotalBytes} bytes in total (at {entryName}).",
                $"it unpacks to more than {UnsafeZipException.Size(Limits.MaxTotalBytes)}, the most Lilia reads");
    }
}

/// <summary>Counts what it reads; throws past the entry or archive limit.</summary>
internal sealed class BoundedReadStream(Stream inner, string name, ZipBudget budget) : Stream
{
    private long _read;

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        Count(await inner.ReadAsync(buffer, ct));
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        Count(await inner.ReadAsync(buffer.AsMemory(offset, count), ct));

    private int Count(int n)
    {
        _read += n;
        if (_read > budget.Limits.MaxEntryBytes)
            throw new UnsafeZipException($"{name} decompressed past {budget.Limits.MaxEntryBytes} bytes.",
                $"one file inside it, {name}, unpacks to more than {UnsafeZipException.Size(budget.Limits.MaxEntryBytes)}, the most Lilia reads for one file");
        budget.Charge(n, name);
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}

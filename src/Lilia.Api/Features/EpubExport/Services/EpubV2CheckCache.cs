using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Api.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// The checkers' verdict on a book, kept by what the book holds (4 Dec 2026, the tester's retest: Calculus Made Easy took
/// 94 s to export with the check and 69 s again the second time). The test copy's log showed the export itself was
/// already cached the second time (1,887 of 1,887 blocks from the fragment cache, 1.4 s): the 66 s were EPUBCheck (37 s)
/// and Ace (66 s, side by side) checking the very same book again. The book's bytes are the same but for the export's
/// time in the package (<c>dcterms:modified</c>), so the key is a hash of every file in the book with that time masked,
/// the version, whether Ace ran and on how many blocks, and the checkers themselves (their path, size and date).
///
/// <list type="bullet">
/// <item><b>What is kept:</b> a check that finished (passed or failed, with its findings and tools); never one that
/// couldn't run or ran out of time, which runs again.</item>
/// <item><b>Where:</b> this process's memory, then the person's Redis store (<see cref="UserCache"/>, kind
/// <c>epubchk</c>, the export job's owner), so it outlives a restart and goes with their account.</item>
/// <item><b>What a cached verdict skips:</b> the two checkers and the findings' recording (they were recorded when the
/// check ran).</item>
/// </list>
/// </summary>
public static class EpubV2CheckCache
{
    public const string Kind = "epubchk";
    /// <summary>Bumped when what a check finds, or how it is placed, changes.</summary>
    public const string CheckVersion = "2026-12-04.1";

    private static readonly MemoryCache Memory = new(new MemoryCacheOptions { SizeLimit = 16L * 1024 * 1024 });

    // The export's time in the package (dcterms:modified, dc:date): the only part of the book that differs between two
    // exports of the same content.
    private static readonly Regex Timestamp = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z", RegexOptions.Compiled);

    /// <summary>Empties this process's memory (tests).</summary>
    internal static void ForgetMemory() => Memory.Compact(1.0);

    /// <summary>The key for checking <paramref name="epubPath"/> with these checkers and settings.</summary>
    public static string Key(string epubPath, string version, bool ace, int aceBudget, IEnumerable<string> checkers)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) => hash.AppendData(Encoding.UTF8.GetBytes(s + "\u0000"));
        Add(CheckVersion);
        Add(version);
        Add(ace ? "ace" : "no-ace");
        Add(aceBudget.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var tool in checkers)
        {
            var info = new FileInfo(tool);
            Add(info.Exists ? $"{tool}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : tool);
        }
        using (var zip = ZipFile.OpenRead(epubPath))
        {
            foreach (var entry in zip.Entries)
            {
                Add(entry.FullName);
                using var stream = entry.Open();
                if (entry.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase))
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    Add(Timestamp.Replace(reader.ReadToEnd(), "T"));
                    continue;
                }
                var buffer = new byte[81920];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
                Add("");
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static async Task<EpubV2GateReport?> GetAsync(string key)
    {
        if (Memory.TryGetValue(key, out EpubV2GateReport? known) && known is not null) return known;
        var bytes = await UserCache.GetAsync(Kind, key);
        if (bytes is null || Read(bytes) is not { } found) return null;
        Remember(key, found, bytes.Length);
        return found;
    }

    /// <summary>Keeps a check that finished; one that couldn't run or ran out of time is not kept.</summary>
    public static async Task SetAsync(string key, EpubV2GateReport report)
    {
        if (report.Unavailable is not null || report.TimedOut is not null) return;
        var bytes = Write(report);
        Remember(key, report, bytes.Length);
        await UserCache.SetAsync(Kind, key, bytes);
    }

    private static void Remember(string key, EpubV2GateReport report, int size) =>
        Memory.Set(key, report, new MemoryCacheEntryOptions { Size = size + 256, SlidingExpiration = TimeSpan.FromHours(12) });

    private sealed record KeptCheck(int F, bool Passed, string Version, List<EpubV2Finding> Findings, Dictionary<string, string> Tools, int? AceRead, int? AceOf);

    internal static byte[] Write(EpubV2GateReport r) => JsonSerializer.SerializeToUtf8Bytes(new KeptCheck(1, r.Passed, r.Version, r.Findings.ToList(),
        r.Tools.ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal), r.AceChapters?.Read, r.AceChapters?.Of));

    internal static EpubV2GateReport? Read(byte[] bytes)
    {
        try
        {
            var k = JsonSerializer.Deserialize<KeptCheck>(bytes);
            if (k is null || k.F != 1) return null;
            return new EpubV2GateReport(k.Passed, k.Version, k.Findings, k.Tools, null)
            {
                AceChapters = k.AceRead is { } read && k.AceOf is { } of ? (read, of) : null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>One checker message as the checker wrote it: where in the book, not yet placed on a block.</summary>
public sealed record EpubCheckMessage(string Tool, string Severity, string Id, string Message, string? File, int? Line, string? ElementId)
{
    /// <summary>Stops a file: an EPUBCheck fatal or error, an Ace critical or serious violation (as <see cref="EpubV2Finding.Blocks"/>).</summary>
    public bool Blocks => Tool == "epubcheck" ? Severity is "fatal" or "error" : Severity is "critical" or "serious";
}

/// <summary>
/// Reading EPUBCheck's and Ace's JSON reports (12 Dec 2026: taken out of <see cref="EpubV2Gate"/> so the export gate and
/// the upload validator read them the same way). The gate then places each message on a block; the validator, which has
/// no blocks, gives them as they are.
/// </summary>
public static class EpubCheckReports
{
    private static readonly Regex CssId = new(@"#([A-Za-z][\w.\-]*)", RegexOptions.Compiled);

    /// <summary>
    /// EPUBCheck's messages (usage, info and suppressed left out), one per location (at most 20 per message), and the
    /// checker's name and version ("EPUBCheck 5.4.0").
    /// </summary>
    public static (string Tool, List<EpubCheckMessage> Messages) ReadEpubCheck(JsonElement root)
    {
        var tool = root.TryGetProperty("checker", out var checker) && checker.TryGetProperty("checkerVersion", out var v)
            ? "EPUBCheck " + v.GetString() : "EPUBCheck";
        var messages = new List<EpubCheckMessage>();
        foreach (var m in root.GetProperty("messages").EnumerateArray())
        {
            var severity = (m.GetProperty("severity").GetString() ?? "").ToLowerInvariant();
            if (severity is "usage" or "info" or "suppressed") continue;
            var id = m.GetProperty("ID").GetString() ?? "";
            var text = m.GetProperty("message").GetString() ?? "";
            var locations = m.TryGetProperty("locations", out var locs) ? locs.EnumerateArray().ToList() : new List<JsonElement>();
            if (locations.Count == 0) locations.Add(default);
            foreach (var loc in locations.Take(20))
            {
                string? file = null;
                int? line = null;
                if (loc.ValueKind == JsonValueKind.Object)
                {
                    file = loc.TryGetProperty("path", out var path) ? path.GetString() : null;
                    line = loc.TryGetProperty("line", out var l) && l.TryGetInt32(out var n) && n > 0 ? n : null;
                }
                messages.Add(new EpubCheckMessage("epubcheck", severity, id, text, file, line, null));
            }
        }
        return (tool, messages);
    }

    /// <summary>
    /// Ace's failed assertions, each with the file it is in, the line its CFI points at in <paramref name="book"/> (when
    /// given) and the id its CSS pointer names; and the checker's name and version ("Ace 1.3.2").
    /// </summary>
    public static (string Tool, List<EpubCheckMessage> Messages) ReadAce(JsonElement root, ZipArchive? book)
    {
        var tool = "Ace";
        if (root.TryGetProperty("earl:assertedBy", out var by) && by.TryGetProperty("doap:release", out var rel)
            && rel.TryGetProperty("doap:revision", out var revision))
            tool = "Ace " + revision.GetString();
        var messages = new List<EpubCheckMessage>();
        // Each content document read once, however many findings it has; one over 8 MB isn't read (no line then).
        var pages = new Dictionary<string, string?>(StringComparer.Ordinal);
        int? Line(string? file, string cfi)
        {
            if (book is null || file is null) return null;
            if (!pages.TryGetValue(file, out var page)) pages[file] = page = Page(book, file);
            if (page is null) return null;
            try { return EpubV2Gate.CfiLine(page, cfi); }
            catch (XmlException) { return null; }
        }
        WalkAce(root, null, messages, Line);
        return (tool, messages);
    }

    private static void WalkAce(JsonElement e, string? file, List<EpubCheckMessage> messages, Func<string?, string, int?> cfiLine)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in e.EnumerateArray()) WalkAce(x, file, messages, cfiLine);
            return;
        }
        if (e.ValueKind != JsonValueKind.Object) return;
        if (e.TryGetProperty("earl:testSubject", out var subject) && subject.TryGetProperty("url", out var url)) file = url.GetString()?.TrimStart('/');
        if (e.TryGetProperty("earl:test", out var test) && test.TryGetProperty("earl:impact", out var impact)
            && e.TryGetProperty("earl:result", out var res) && res.TryGetProperty("earl:outcome", out var outcome) && outcome.GetString() == "fail")
        {
            var rule = test.TryGetProperty("dct:title", out var t) ? t.GetString() ?? "?" : "?";
            var text = res.TryGetProperty("dct:description", out var d) ? d.GetString() ?? rule : rule;
            string? cssId = null;
            if (res.TryGetProperty("earl:pointer", out var pointer) && pointer.TryGetProperty("css", out var css) && css.ValueKind == JsonValueKind.Array)
                cssId = css.EnumerateArray().Select(x => x.GetString() ?? "").Select(x => CssId.Matches(x).LastOrDefault()?.Groups[1].Value).FirstOrDefault(x => x is not null);
            // Ace's CSS pointer names an id only when the element or an ancestor has one, and a paragraph has none, so an
            // Ace finding was never placed on its block ("Show in the editor" had nowhere to go; 3 Dec 2026). Its CFI
            // gives the element: its line in the file places it, as EPUBCheck's line does.
            int? line = null;
            if (res.TryGetProperty("earl:pointer", out var at) && at.TryGetProperty("cfi", out var cfis) && cfis.ValueKind == JsonValueKind.Array
                && cfis.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrEmpty(x)) is { } cfi)
                line = cfiLine(file, cfi);
            messages.Add(new EpubCheckMessage("ace", (impact.GetString() ?? "").ToLowerInvariant(), rule, text, file, line, cssId));
        }
        foreach (var p in e.EnumerateObject())
            if (p.Name != "earl:testSubject") WalkAce(p.Value, file, messages, cfiLine);
    }

    /// <summary>A content document of the book as text (by its path, else its file name), or null when missing or over 8 MB.</summary>
    private static string? Page(ZipArchive book, string file)
    {
        var name = Path.GetFileName(file);
        var entry = book.Entries.FirstOrDefault(en => en.FullName == file || Path.GetFileName(en.FullName) == name);
        if (entry is null || entry.Length > 8 * 1024 * 1024) return null;
        try
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return null; }
    }
}

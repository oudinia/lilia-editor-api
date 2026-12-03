using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Lilia.Admin.Data;

/// <summary>One import review in the list: when, whose (masked), how it came, the verdict and the one-line summary.</summary>
public sealed record ImportReviewRow(
    long Id, DateTime ImportedAt, string Email, string Via, string? SourceFormat, string Verdict, int ProblemCount,
    int? ImporterScore, string Summary);

/// <summary>A red flag the checker found: its kind, how serious, how many, plain words, up to five short snippets.</summary>
public sealed record ImportFinding(
    string Kind, string Severity, int Count, string Title, string Detail, IReadOnlyList<ImportFindingExample> Examples,
    bool ImporterFlagged);

/// <summary>A snippet of a block (at most 80 characters) and the block it comes from.</summary>
public sealed record ImportFindingExample(string? BlockId, string Text);

/// <summary>What the importer itself said for this import (grouped by code), as it recorded it.</summary>
public sealed record ImporterDiagnostic(string? Category, string? Severity, string? Code, int Count, string? Message);

/// <summary>A document's newest import review, for the link from its owner's page and its structure page (3 Dec 2026).</summary>
public sealed record ImportReviewLink(long Id, string Verdict, int ProblemCount, string Via, string? SourceFormat, int? ImporterScore);

/// <summary>One review in full, for its page.</summary>
public sealed record ImportReview(
    long Id, string? SessionId, string DocumentId, string UserId, string Email, string? SourceFormat, string Via,
    DateTime ImportedAt, DateTime ReviewedAt, string Verdict, int ProblemCount, int? ImporterScore, int ImporterWarnings,
    int BlockCount, IReadOnlyList<KeyValuePair<string, int>> BlockTypes, string Summary, string CheckerVersion, bool HasSource,
    IReadOnlyList<ImportFinding> Findings, IReadOnlyList<ImporterDiagnostic> Diagnostics);

/// <summary>
/// Import reviews (2 Dec 2026, the owner: "make diagnostic reports one by one in admin tool. you can create a small local
/// database at first, with summaries and elements regarding the diagnostics"). A script on the server,
/// <c>/home/oudinia/workspace/lilia/ops/import-review.py</c>, reads each new user import from the database (read-only),
/// runs the red-flag checks of the import-review skill on its blocks and writes one review to a small SQLite file.
/// This reads that file, read-only: masked emails and short snippets only, never a whole document.
/// The file's path is <c>ImportReviews:DbPath</c>, by default <c>~/lilia-data/import-reviews/reviews.db</c>; when it
/// isn't there yet the pages say how reviews get there.
/// </summary>
public sealed class ImportReviews(IConfiguration configuration)
{
    public const string DefaultRelativePath = "lilia-data/import-reviews/reviews.db";

    public string DbPath { get; } = configuration["ImportReviews:DbPath"] is { Length: > 0 } p
        ? p
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DefaultRelativePath);

    /// <summary>Whether the checker has written its file yet.</summary>
    public bool Available => File.Exists(DbPath);

    private SqliteConnection Open()
    {
        // Read-only, and no pool: the script rewrites the file every 15 minutes, and nothing here should hold it.
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        c.Open();
        return c;
    }

    /// <summary>The newest reviews first; with <paramref name="problemsOnly"/>, those with problems or no blocks.</summary>
    public async Task<IReadOnlyList<ImportReviewRow>> ListAsync(bool problemsOnly, int limit = 300, CancellationToken ct = default)
    {
        if (!Available) return [];
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            select id, imported_at, user_email_masked, via, source_format, verdict, problem_count, importer_score, summary
              from reviews {(problemsOnly ? "where verdict <> 'good'" : "")}
             order by imported_at desc, id desc limit $limit
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        var rows = new List<ImportReviewRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new ImportReviewRow(r.GetInt64(0), Utc(r.GetString(1)), r.GetString(2), r.GetString(3), Str(r, 4),
                r.GetString(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetInt32(7), r.GetString(8)));
        return rows;
    }

    /// <summary>How many reviews there are, and how many found problems (the list's line above the table).</summary>
    public async Task<(int All, int Problems)> CountsAsync(CancellationToken ct = default)
    {
        if (!Available) return (0, 0);
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "select count(*), coalesce(sum(verdict <> 'good'), 0) from reviews";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return (r.GetInt32(0), r.GetInt32(1));
    }

    /// <summary>
    /// The newest review of each of these documents, by document id (lower-case, as the checker writes it); documents without
    /// one are left out. Empty when the checker's file isn't there.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ImportReviewLink>> ForDocumentsAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct = default)
    {
        var found = new Dictionary<string, ImportReviewLink>(StringComparer.OrdinalIgnoreCase);
        if (!Available || documentIds.Count == 0) return found;
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        var names = documentIds.Select((id, i) =>
        {
            cmd.Parameters.AddWithValue($"$d{i}", id.ToString());
            return $"$d{i}";
        }).ToList();
        cmd.CommandText = $"""
            select document_id, id, verdict, problem_count, via, source_format, importer_score
              from reviews where lower(document_id) in ({string.Join(", ", names)})
             order by reviewed_at desc, id desc
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            found.TryAdd(r.GetString(0).ToLowerInvariant(), new ImportReviewLink(r.GetInt64(1), r.GetString(2), r.GetInt32(3), r.GetString(4), Str(r, 5),
                r.IsDBNull(6) ? null : r.GetInt32(6)));
        return found;
    }

    /// <summary>One review with its findings and the importer's diagnostics, or null.</summary>
    public async Task<ImportReview?> GetAsync(long id, CancellationToken ct = default)
    {
        if (!Available) return null;
        await using var c = Open();
        ImportReview? review;
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                select id, session_id, document_id, user_id, user_email_masked, source_format, via, imported_at, reviewed_at,
                       verdict, problem_count, importer_score, importer_warnings, block_count, block_types, summary,
                       checker_version, has_source
                  from reviews where id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            review = new ImportReview(r.GetInt64(0), Str(r, 1), r.GetString(2), r.GetString(3), r.GetString(4), Str(r, 5),
                r.GetString(6), Utc(r.GetString(7)), Utc(r.GetString(8)), r.GetString(9), r.GetInt32(10),
                r.IsDBNull(11) ? null : r.GetInt32(11), r.GetInt32(12), r.GetInt32(13), BlockTypes(r.GetString(14)),
                r.GetString(15), r.GetString(16), r.GetInt32(17) != 0, [], []);
        }

        var findings = new List<ImportFinding>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                select kind, severity, count, title, detail, examples, importer_flagged from findings where review_id = $id
                 order by case severity when 'high' then 0 when 'medium' then 1 else 2 end, count desc, id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                findings.Add(new ImportFinding(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4),
                    Examples(r.GetString(5)), r.GetInt32(6) != 0));
        }

        var diagnostics = new List<ImporterDiagnostic>();
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                select category, severity, code, count, message from importer_diagnostics where review_id = $id
                 order by case lower(coalesce(severity, '')) when 'error' then 0 when 'warning' then 1 else 2 end, count desc, id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                diagnostics.Add(new ImporterDiagnostic(Str(r, 0), Str(r, 1), Str(r, 2), r.GetInt32(3), Str(r, 4)));
        }
        return review with { Findings = findings, Diagnostics = diagnostics };
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    internal static DateTime Utc(string iso) =>
        DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? t : DateTime.MinValue;

    private static IReadOnlyList<KeyValuePair<string, int>> BlockTypes(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? [])
                .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        }
        catch (JsonException) { return []; }
    }

    private static IReadOnlyList<ImportFindingExample> Examples(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray()
                .Select(e => new ImportFindingExample(
                    e.TryGetProperty("block_id", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null,
                    e.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : ""))
                .Take(5).ToList();
        }
        catch (JsonException) { return []; }
    }

    /// <summary>The format in plain words.</summary>
    public static string FormatName(string? format) => (format ?? "").ToLowerInvariant() switch
    {
        "tex" or "latex" => "LaTeX",
        "zip" => "LaTeX project",
        "docx" => "Word",
        "pdf" => "PDF",
        "md" or "markdown" => "Markdown",
        "epub" => "EPUB",
        "lml" => "LML",
        "" => "—",
        var f => f,
    };

    /// <summary>The verdict as a chip's words and class.</summary>
    public static (string Text, string Css) VerdictChip(string verdict) => verdict switch
    {
        "good" => ("Imported well", "ok"),
        "empty" => ("No blocks", "bad"),
        _ => ("Problems", "warn"),
    };
}

using Lilia.Core.Models.Epub;

namespace Lilia.Api.Features.EpubImport.Contracts;

/// <summary>
/// The EPUB import onto the catalog (piece 3, 3 Dec 2026), as the rest of the API uses it: the setting that turns it on,
/// the importer, and what it returns. Its workings are internal to the EPUB slice (<c>Features/EpubExport/Import</c>,
/// beside the catalog it reads).
/// </summary>
public static class EpubImportV2Setting
{
    /// <summary><c>Features:EpubImportV2</c> (<c>Features__EpubImportV2</c>): off by default; off, the old importer runs.</summary>
    public const string Name = "Features:EpubImportV2";

    public static bool IsOn(IConfiguration config) => config.GetValue<bool>(Name);
}

/// <summary>Reads an .epub into blocks through the EPUB catalog, a chapter at a time.</summary>
public interface IEpubV2Importer
{
    Task<EpubV2ImportResult> ImportAsync(Stream epub, CancellationToken ct = default);
}

/// <summary>What one book's import made: its details, its blocks in reading order, and what it couldn't map.</summary>
public sealed class EpubV2ImportResult
{
    public required EpubMetadata Metadata { get; init; }
    public required List<EpubV2ImportedBlock> Blocks { get; init; }
    public required List<EpubV2ImportDiagnostic> Diagnostics { get; init; }
    /// <summary>The OPF's version (<c>3.0</c>, <c>2.0</c>).</summary>
    public string PackageVersion { get; init; } = "";
    /// <summary>Why the file isn't a book (no package document), or null.</summary>
    public string? NotABook { get; init; }
    public int Chapters { get; init; }
    public int Formulas { get; init; }
    public int FormulasConverted { get; init; }
    public int Images { get; init; }
    /// <summary>The largest chapter file read (uncompressed bytes): the most one parse holds at a time.</summary>
    public long LargestChapterBytes { get; init; }
    public TimeSpan Elapsed { get; init; }
}

/// <summary>A block the import made, in reading order, as the review stages it.</summary>
public sealed class EpubV2ImportedBlock
{
    public string Id { get; } = $"blk_{Guid.NewGuid():N}";
    public required string Type { get; init; }
    public required Dictionary<string, object?> Content { get; init; }
    public int Confidence { get; set; } = 90;
    public List<string> Warnings { get; } = new();
    /// <summary>The catalog row it came from (<c>type/variant</c>), or <c>fallback</c>.</summary>
    public string Source { get; init; } = "";
    /// <summary>The element's id in the book: becomes the block's label when something links to it.</summary>
    public string? Anchor { get; set; }
    /// <summary>Whether the block opens a file in the export (its row's <c>file_split</c>).</summary>
    public bool StartsFile { get; init; }
}

/// <summary>One import diagnostic, as <c>import_diagnostics</c> stores it.</summary>
public sealed record EpubV2ImportDiagnostic(string Category, string Severity, string Code, string Message, string? Action = null,
    string? BlockId = null, string? ElementPath = null, string? Snippet = null);


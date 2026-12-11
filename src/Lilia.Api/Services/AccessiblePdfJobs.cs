using System.Collections.Concurrent;

namespace Lilia.Api.Services;

/// <summary>
/// Accessible PDFs being compiled, by document version and options: one compile per key, apart from any request. Moved out
/// of ExportController (11 Dec 2026) so the connector's <c>export_document</c> with <c>accessible</c> waits on the same
/// compile as the Export dialog. LaTeX's tagged PDF/UA-2 (LuaLaTeX) takes a minute or more, longer than an MCP call or
/// Cloudflare (about 125 s) waits; the callers answer "still preparing" and the next ask finds the same compile running,
/// or its PDF in the compile cache once it is done (CompileCache.Versions, DocumentExportService).
/// </summary>
public static class AccessiblePdfJobs
{
    /// <summary>The engine hint that makes the accessible PDF (DocumentExportService).</summary>
    public const string Engine = "tagged";

    private static readonly ConcurrentDictionary<string, Task<(byte[] Pdf, string Engine)>> Running = new();

    /// <summary>
    /// The accessible PDF's compile for this key, started once in a scope of its own, detached from the request. A finished
    /// one is gone at once (its PDF is in the compile cache). A failed one is gone at once too, so the Export dialog may
    /// retry; <paramref name="keepFailure"/> keeps it that long instead, for a caller that asks again only every so often
    /// (the connector: an assistant calling again after "still preparing" would otherwise start the failed compile again
    /// and never read its error).
    /// </summary>
    public static Task<(byte[] Pdf, string Engine)> Start(IServiceScopeFactory scopes, string key, Guid documentId,
        string? look = null, bool printSafe = false, TimeSpan? keepFailure = null)
    {
        var job = Running.GetOrAdd(key, _ => Task.Run(async () =>
        {
            Lilia.Engines.CompileSlots.Detach();
            using var scope = scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IDocumentExportService>()
                .ExportToPdfWithEngineAsync(documentId, Engine, look, printSafe);
        }));
        _ = job.ContinueWith(async done =>
        {
            if (done.IsFaulted && keepFailure is { } keep && keep > TimeSpan.Zero) await Task.Delay(keep);
            Running.TryRemove(new KeyValuePair<string, Task<(byte[] Pdf, string Engine)>>(key, job));
        }, TaskScheduler.Default);
        return job;
    }

    /// <summary>
    /// The key of a document's accessible PDF with its own look, as the Export dialog's request makes it: the same version,
    /// the same key, so the connector and the editor share one compile. Null when the document has no version (none such).
    /// </summary>
    public static async Task<string?> KeyAsync(DocumentVersions versions, Guid documentId, bool watermarked, CancellationToken ct = default) =>
        await versions.OfAsync(documentId, ct) is { } version
            ? DocumentVersions.OutputKey(version, "pdf", Engine, null, null, watermarked ? "watermark" : null)
            : null;
}

using Lilia.Engines;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Services;

/// <summary>
/// The numbers of a just-imported document's labels, measured right after the import (3 Dec 2026). The tester's LaTeX
/// book showed every <c>\ref</c> to a chapter as ▯ in the editor until the first PDF compile: the editor prints only
/// numbers a compile measured (SPEC-references: "a number nobody measured is not a number we will invent"), and an
/// imported document had none yet. So, once the import is finished, one LaTeX run in the background (the .aux only)
/// keeps every label's number and page on the document, as a PDF export does (<c>Document.LabelNumbers</c>); the
/// editor's references index then reads them without a compile of its own.
///
/// <para>Only for a document whose blocks refer to a label; best effort (a failure leaves the document as it was, the
/// next PDF compile numbers it); never blocks the import; one at a time on the machine, so a burst of imports doesn't
/// take every compile slot.</para>
/// </summary>
public sealed class ImportedLabelNumbers
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static readonly System.Text.RegularExpressions.Regex AnyUse = new(
        @"\\(?:ref|eqref|cref|Cref|autoref|pageref|nameref)\*?\{|@ref\{|[A-Za-z]~\((?:eq|fig|tbl|tab|sec|chap|thm|lem|alg):",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger _logger;

    public ImportedLabelNumbers(IServiceScopeFactory scopes, ILogger logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    /// <summary>Starts the measure for <paramref name="documentId"/> in the background; returns at once.</summary>
    public Task Schedule(Guid documentId) => Task.Run(async () =>
    {
        CompileSlots.Detach();
        try { await MeasureAsync(documentId); }
        catch (Exception ex) { _logger.LogInformation(ex, "[Import] label numbers for {DocumentId} not measured", documentId); }
    });

    /// <summary>The measure itself: true when numbers were kept.</summary>
    public async Task<bool> MeasureAsync(Guid documentId, CancellationToken ct = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
        var texts = await db.Blocks.AsNoTracking().Where(b => b.DocumentId == documentId).Select(b => b.Content).ToListAsync(ct);
        if (!texts.Any(c => c != null && AnyUse.IsMatch(c.RootElement.GetRawText()))) return false;

        await OneAtATime.WaitAsync(ct);
        try
        {
            var latex = await scope.ServiceProvider.GetRequiredService<IRenderService>().RenderToLatexAsync(documentId);
            if (string.IsNullOrWhiteSpace(latex)) return false;
            var aux = await scope.ServiceProvider.GetRequiredService<ILaTeXRenderService>().RenderToAuxAsync(latex, timeout: 120);
            var stored = LabelNumbers.FromAux(aux);
            if (stored is null) return false;
            var now = DateTime.UtcNow;
            // Only when no compile kept numbers meanwhile (a PDF export's are newer and as good).
            var kept = await db.Documents.Where(d => d.Id == documentId && d.LabelNumbers == null)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.LabelNumbers, stored).SetProperty(d => d.LabelNumbersAt, now), ct);
            _logger.LogInformation("[Import] label numbers for {DocumentId}: {Kept}", documentId, kept > 0 ? "kept" : "a compile kept them first");
            return kept > 0;
        }
        finally
        {
            OneAtATime.Release();
        }
    }
}

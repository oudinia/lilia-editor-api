using System.Diagnostics;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Engines;

namespace Lilia.Api.Services;

/// <summary>
/// The accessible PDF's formulas with spoken descriptions (13 Dec 2026, the accessible-maths push): each formula of the
/// tagged LaTeX is read by KaTeX (MathML, the converter the EPUB uses, with the document's editor macros), spoken by
/// <see cref="IMathSpeech"/>, and given its words with <see cref="TaggedMathAlt"/>. A formula KaTeX or the engine can't
/// read gets no words and keeps its MathML alone, as before; speech missing altogether leaves the LaTeX untouched. Never
/// fails the export.
///
/// <para><b>On by default</b> (<c>Export:SpokenMathAlt</c>, false turns it off). Weighed on 13 Dec 2026: a PDF
/// <c>/Alt</c> tells a reader to say it instead of the formula's contents, so a MathML-aware reader might not step through
/// the MathML. But Mohammed's test with NVDA and Edge showed Edge reads the PDF's text layer, not its MathML: without an
/// <c>/Alt</c> the formulas came out as glyph soup ("∂ u ∂ t = α ∂ 2 u…", U+FE02 for the big brackets). The words are
/// what that reader can say.</para>
/// </summary>
public sealed class TaggedMathSpeech
{
    private readonly IEpubV2MathConverter _katex;
    private readonly IMathSpeech _speech;
    private readonly ILogger<TaggedMathSpeech> _logger;
    private readonly bool _enabled;

    public TaggedMathSpeech(IEpubV2MathConverter katex, IMathSpeech speech, ILogger<TaggedMathSpeech> logger, IConfiguration? config = null)
    {
        _katex = katex;
        _speech = speech;
        _logger = logger;
        _enabled = config?.GetValue<bool?>("Export:SpokenMathAlt") ?? true;
    }

    /// <summary>Whether the PDF's formulas get spoken alt text here (<c>Export:SpokenMathAlt</c>, true by default).</summary>
    public bool Enabled => _enabled;

    /// <summary>How the last call went, for the log and the tests.</summary>
    public sealed record Outcome(int Formulas, int Spoken, long Milliseconds);

    public async Task<(string Latex, Outcome Outcome)> AddAsync(string latex, string? language, string? customPreamble, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        if (!_enabled || !_speech.Available) return (latex, new Outcome(0, 0, 0));
        try
        {
            var formulas = TaggedMathAlt.Find(latex);
            if (formulas.Count == 0) return (latex, new Outcome(0, 0, clock.ElapsedMilliseconds));
            var locale = _speech.LocaleFor(language);
            var macros = MathMacros.ForEditor(customPreamble);
            // Each different formula once, all at once (the KaTeX and speech pools take them in parallel).
            var distinct = formulas.Select(f => (Tex: TaggedMathAlt.ForKatex(f), f.Display)).Distinct().ToList();
            var words = await Task.WhenAll(distinct.Select(async f =>
            {
                var mathml = await _katex.ToMathMLAsync(f.Tex, f.Display, macros, ct);
                return mathml is null ? null : (await _speech.SpeakAsync(mathml, locale, ct)).Text;
            }));
            var byFormula = distinct.Zip(words).ToDictionary(p => p.First, p => p.Second);
            var spoken = formulas.Select(f => byFormula[(TaggedMathAlt.ForKatex(f), f.Display)]).ToList();
            var outcome = new Outcome(formulas.Count, spoken.Count(s => !string.IsNullOrWhiteSpace(s)), clock.ElapsedMilliseconds);
            _logger.LogInformation("[Export] Accessible PDF: {Spoken} of {Formulas} formulas have spoken alt text ({Locale}, {Ms} ms)",
                outcome.Spoken, outcome.Formulas, locale, outcome.Milliseconds);
            return (TaggedMathAlt.Apply(latex, formulas, spoken), outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[Export] Accessible PDF: spoken alt text skipped; formulas keep their MathML alone");
            return (latex, new Outcome(0, 0, clock.ElapsedMilliseconds));
        }
    }
}

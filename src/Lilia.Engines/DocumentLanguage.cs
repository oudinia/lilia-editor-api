using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Entities;

namespace Lilia.Engines;

/// <summary>
/// How one language is typeset (19 Oct). <c>Babel</c>: babel's name for it. <c>Engine</c>: the least
/// engine that sets it (Cyrillic and Greek need fontspec's Unicode faces; Arabic and Hebrew need
/// LuaLaTeX, which orders mixed right-to-left and left-to-right text by itself; Chinese, Japanese and
/// Korean need XeLaTeX's xeCJK). <c>Options</c>: babel options that keep Lilia's look (lists, maths,
/// section numbers) where the language would change it. <c>Provide</c>: loaded from babel's .ini
/// files rather than an option. <c>Fonts</c>: after fontspec, the faces the script needs.
/// <c>Cleveref</c>: cleveref's name for it, when cleveref knows it. <c>Native</c> and <c>English</c>: its name in itself
/// and in English, for the pickers (GET /api/documents/languages; 12 Dec 2026, Oussama: "the language is backend only").
/// </summary>
public sealed record LanguageSpec(
    string Code, string Babel, LatexEngine Engine,
    string? Options = null, string? Setup = null, bool Provide = false, string? Fonts = null,
    string? Cleveref = null, bool Rtl = false, bool Cjk = false, string Native = "", string English = "");

/// <summary>
/// The words a language prints for Lilia's own headings and caption labels, as babel prints them in the PDF
/// (<see cref="DocumentLanguage.NamesByLanguage"/>; 17 Nov 2026, launch-bot #156).
/// </summary>
public sealed record LanguageNames(
    string Abstract, string Figure, string Table, string References, string Contents, string CaptionSeparator = ": ")
{
    public static readonly LanguageNames English = new("Abstract", "Figure", "Table", "References", "Contents");
}

/// <summary>
/// The document's language in its PDF (19 Oct; the user: "support more languages, keep the UI with
/// the chosen ones"). Until now every PDF was English: a French document printed "Contents",
/// "Figure 1" and "References" and hyphenated as English, and Arabic did not run right to left.
///
/// <para><c>Document.Language</c> is a code from <see cref="Specs"/>, or <c>auto</c> (the default):
/// the language is then read from the text (<see cref="Detect"/>), English when unsure. English adds
/// nothing to the preamble, so an English document compiles exactly as before. A document whose own
/// preamble or class already loads babel or polyglossia keeps its own choice.</para>
///
/// <para>Babel's shorthands are off: no character becomes active, so nothing an author types changes
/// meaning (French ":" or Spanish "&lt;" in TikZ, for instance). Each line here was compiled with
/// pdflatex, xelatex or lualatex before it was written (sample documents in RoutingMeasure's sibling,
/// DocumentLanguageTests).</para>
/// </summary>
public static class DocumentLanguage
{
    public const string Auto = "auto";

    public static readonly IReadOnlyDictionary<string, LanguageSpec> Specs = new[]
    {
        new LanguageSpec("en", "english", LatexEngine.Pdflatex, Native: "English", English: "English", Cleveref: "english"),
        new LanguageSpec("en-GB", "british", LatexEngine.Pdflatex, Native: "English (UK)", English: "English (UK)", Cleveref: "english"),
        // Tableau, as French writers say (babel-french prints "Table"); captions not in small capitals, like every other language here.
        new LanguageSpec("fr", "french", LatexEngine.Pdflatex, Native: "Français", English: "French",
            Setup: @"\frenchsetup{StandardLists=true,SmallCapsFigTabCaptions=false}" + "\n" + @"\addto\captionsfrench{\def\tablename{Tableau}}",
            Cleveref: "french"),
        new LanguageSpec("de", "ngerman", LatexEngine.Pdflatex, Native: "Deutsch", English: "German", Cleveref: "ngerman"),
        new LanguageSpec("es", "spanish", LatexEngine.Pdflatex, Native: "Español", English: "Spanish", Options: "es-noshorthands,es-nodecimaldot,es-tabla,es-nosectiondot,es-nolists", Cleveref: "spanish"),
        new LanguageSpec("it", "italian", LatexEngine.Pdflatex, Native: "Italiano", English: "Italian", Cleveref: "italian"),
        new LanguageSpec("pt", "portuguese", LatexEngine.Pdflatex, Native: "Português", English: "Portuguese"),
        new LanguageSpec("nl", "dutch", LatexEngine.Pdflatex, Native: "Nederlands", English: "Dutch", Cleveref: "dutch"),
        new LanguageSpec("pl", "polish", LatexEngine.Pdflatex, Native: "Polski", English: "Polish"),
        new LanguageSpec("sv", "swedish", LatexEngine.Pdflatex, Native: "Svenska", English: "Swedish", Cleveref: "swedish"),
        new LanguageSpec("tr", "turkish", LatexEngine.Pdflatex, Native: "Türkçe", English: "Turkish"),
        new LanguageSpec("ru", "russian", LatexEngine.Lualatex, Native: "Русский", English: "Russian", Cleveref: "russian"),
        // From babel's .ini: the classic option, on LuaLaTeX with Lilia's packages, printed a lunate epsilon (ϵ) for ε.
        new LanguageSpec("el", "greek", LatexEngine.Lualatex, Native: "Ελληνικά", English: "Greek", Provide: true),
        new LanguageSpec("ar", "arabic", LatexEngine.Lualatex, Native: "العربية", English: "Arabic", Provide: true, Rtl: true,
            // Amiri has no italic. Substituted by the upright face, italic and upright were one font, and babel's Latin
            // runs (onchar fonts) took the italic Latin face for both: after one \em every Latin word stayed italic,
            // a whole English reference among them (18 Nov 2026, launch-bot #154). Arabic has no true italic: emphasis (\em, \emph,
            // \textit) in Arabic prints in Amiri Bold, as Arabic typography emphasises (Oussama, 18 Nov 2026: "yes for bold arabic";
            // a slanted Amiri leaned against the reading direction). Latin text keeps its italics.
            Fonts: @"\babelfont[arabic]{rm}[BoldFont=Amiri-Bold.ttf,ItalicFont=Amiri-Bold.ttf,BoldItalicFont=Amiri-Bold.ttf]{Amiri-Regular.ttf}"),
        // Persian (12 Dec 2026, the accessible-maths audit: "fa" was saved as "auto", so a Persian document printed as Arabic,
        // lang=ar in the PDF and EPUB and the Arabic month names). Babel's own .ini, right to left like Arabic. Amiri is
        // the face: it carries the Persian letters (پ چ ژ گ ی ک) and is the only Arabic-script face TeX Live and this server
        // have (no Vazirmatn or XB Niloofar); emphasis in bold, as in Arabic. Babel's figure word is spelt with the Arabic
        // kaf (شكل): the Persian one (شکل) here, the same letters on the page, the right ones for search and screen readers.
        new LanguageSpec("fa", "persian", LatexEngine.Lualatex, Native: "فارسی", English: "Persian", Provide: true, Rtl: true,
            Setup: @"\setlocalecaption{persian}{figure}{شکل}",
            Fonts: @"\babelfont[persian]{rm}[BoldFont=Amiri-Bold.ttf,ItalicFont=Amiri-Bold.ttf,BoldItalicFont=Amiri-Bold.ttf]{Amiri-Regular.ttf}"),
        new LanguageSpec("he", "hebrew", LatexEngine.Lualatex, Native: "עברית", English: "Hebrew", Provide: true, Rtl: true,
            Fonts: @"\babelfont[hebrew]{rm}[BoldFont=FreeSerifBold.otf,ItalicFont=FreeSerifItalic.otf]{FreeSerif.otf}"),
        new LanguageSpec("zh", "chinese", LatexEngine.Xelatex, Native: "中文", English: "Chinese", Provide: true, Cjk: true),
        new LanguageSpec("ja", "japanese", LatexEngine.Xelatex, Native: "日本語", English: "Japanese", Provide: true, Cjk: true,
            Fonts: @"\setCJKmainfont{ipaexm.ttf}" + "\n" + @"\setCJKsansfont{ipaexg.ttf}"),
        new LanguageSpec("ko", "korean", LatexEngine.Xelatex, Native: "한국어", English: "Korean", Provide: true, Cjk: true,
            Fonts: @"\xeCJKsetup{CJKspace=true}" + "\n" + @"\setCJKmainfont{UnBatang.ttf}"),
    }.ToDictionary(s => s.Code, StringComparer.OrdinalIgnoreCase);

    /// <summary>One language as the pickers show it (GET /api/documents/languages).</summary>
    public sealed record Choice(string Code, string Babel, bool Rtl, string NativeName, string EnglishName);

    /// <summary>
    /// The languages a document may be set to, in <see cref="Specs"/>' order, for the editor's pickers (12 Dec 2026, Oussama:
    /// "the language is backend only"): the web held its own list, so a language added here (Persian) was missing there.
    /// <c>auto</c> is not one: it is the setting that reads the language from the text.
    /// </summary>
    public static IReadOnlyList<Choice> Choices { get; } = Specs.Values
        .Select(s => new Choice(s.Code, s.Babel, s.Rtl, s.Native, s.English)).ToList();

    /// <summary>The codes a document may hold, <c>auto</c> first.</summary>
    public static IReadOnlyList<string> Codes { get; } = new[] { Auto }.Concat(Specs.Keys).ToList();

    /// <summary>A valid stored value for <paramref name="raw"/> (case, region spelling), or null when it is not one.</summary>
    public static string? Normalize(string? raw)
    {
        var s = (raw ?? "").Trim().Replace('_', '-');
        if (s.Length == 0 || s.Equals(Auto, StringComparison.OrdinalIgnoreCase)) return Auto;
        if (Specs.TryGetValue(s, out var spec)) return spec.Code;
        var primary = s.Split('-')[0];
        return Specs.TryGetValue(primary, out var p) ? p.Code : null;
    }

    /// <summary>The language the document is typeset in: its setting, or what its text reads as.</summary>
    public static LanguageSpec For(Document doc)
    {
        var code = Normalize(doc.Language) ?? Auto;
        var detected = Detect(doc);
        if (code == Auto) return Specs[detected];
        // The setting chooses among languages of the text's script. Text in a script the setting cannot
        // print is typeset as that script's language (the user's Arabic document of 19 Oct, set to "en",
        // failed: pdflatex has no Arabic letters). Latin text keeps the chosen language, whatever it is.
        var chosen = Specs[code];
        return Script(detected) != "latin" && Script(detected) != Script(chosen.Code) ? Specs[detected] : chosen;
    }

    /// <summary>The script a language is written in, as far as typesetting cares.</summary>
    public static string Script(string code) => code switch
    {
        "ar" or "fa" => "arabic",
        "he" => "hebrew",
        "zh" or "ja" or "ko" => "cjk-" + code,
        "ru" => "cyrillic",
        "el" => "greek",
        _ => "latin",
    };

    /// <summary>
    /// Whether the document chose its language itself, in what it brings: its class options, its
    /// imported packages or its custom preamble load babel or polyglossia. Then Lilia adds nothing.
    /// </summary>
    public static bool OwnChoice(Document doc, string? importedPackages) =>
        LoadsLanguagePackage(importedPackages) || LoadsLanguagePackage(doc.CustomPreamble) || LoadsLanguagePackage(doc.LatexPackages);

    private static readonly Regex LanguagePackage = new(
        @"\\usepackage\s*(?:\[[^\]]*\])?\s*\{[^}]*(?<![A-Za-z-])(?:babel|polyglossia)(?![A-Za-z-])[^}]*\}|\\setmainlanguage|\\setdefaultlanguage",
        RegexOptions.Compiled);

    private static bool LoadsLanguagePackage(string? s) => !string.IsNullOrEmpty(s) && LanguagePackage.IsMatch(s);

    /// <summary>
    /// The preamble lines that set the language, before Lilia's packages (so hyperref and cleveref
    /// see it). Empty for English: an English document compiles exactly as before.
    /// </summary>
    public static string Preamble(LanguageSpec spec) => Preamble(spec, Array.Empty<LanguageSpec>());

    /// <summary><see cref="Preamble(LanguageSpec)"/>, with right-to-left languages quoted in the text
    /// (<see cref="SecondScripts"/>): babel with bidi, and each switched on by its own letters.</summary>
    public static string Preamble(LanguageSpec spec, IReadOnlyList<LanguageSpec> others)
    {
        if (others.Count > 0) return PreambleWith(spec, others);
        if (spec.Code == "en") return "";
        var sb = new StringBuilder("% Document language: ").Append(spec.Code).Append(" (DocumentLanguage)\n");
        if (spec.Provide)
        {
            sb.Append(spec.Rtl ? @"\usepackage[bidi=basic]{babel}" : @"\usepackage{babel}").Append('\n');
            sb.Append(@"\babelprovide[import,main]{").Append(spec.Babel).Append("}\n");
            // Latin letters in a right-to-left document are English, in the Latin font: set in the Arabic or
            // Hebrew face, their commas and full stops took that script's shapes (، for ,) and 17.8 read 8،17.
            if (spec.Rtl)
            {
                sb.Append(@"\babelprovide[import,onchar=ids fonts]{english}").Append('\n');
                // Code reads left to right whatever the document's language: in an Arabic or Hebrew document a code
                // block was set right to left, print('ok') printed as ('ok')print (the document sweep, L-368, L-397,
                // 16 Nov 2026). Each listing is set in English, which babel lays out left to right.
                sb.Append(RtlCodeHooks);
                sb.Append(RtlLatinReferences);
            }
        }
        else
        {
            var options = "shorthands=off," + (spec.Options is { } o ? o + "," : "") + spec.Babel;
            sb.Append(@"\usepackage[").Append(options).Append("]{babel}\n");
        }
        if (spec.Setup is { } setup) sb.Append(setup).Append('\n');
        if (spec.Cleveref is { } c) sb.Append(@"\PassOptionsToPackage{").Append(c).Append("}{cleveref}\n");
        return sb.ToString();
    }

    /// <summary>A code listing in a right-to-left document, set left to right (in English).</summary>
    internal const string RtlCodeHooks =
        "\\AddToHook{env/lstlisting/before}{\\begin{otherlanguage}{english}}\n\\AddToHook{env/lstlisting/after}{\\end{otherlanguage}}\n";

    /// <summary>
    /// A Latin-script reference in a right-to-left document, set in English, left to right. Each \bibitem whose key
    /// <c>\liliaLtrRefs{…}</c> names (<see cref="LatinReferencesLine"/>, written before the bibliography) runs in
    /// otherlanguage* until the next one or the list's end; the heading keeps the document's word. The entries were
    /// right to left, their full stop at the left of the next line (18 Nov 2026, launch-bot #154). Checked with
    /// lualatex: BibTeX's and Lilia's own lists, \bibitem with and without its [label], natbib and hyperref.
    /// </summary>
    internal const string RtlLatinReferences =
        "\\makeatletter\n"
        + "\\def\\liliaLtrRefs#1{\\@for\\lilia@key:=#1\\do{\\expandafter\\let\\csname lilia@ltr@\\lilia@key\\endcsname\\@empty}}\n"
        + "\\let\\lilia@endref\\relax\n"
        + "\\def\\lilia@ltrref#1{\\ifcsname lilia@ltr@#1\\endcsname\\leavevmode\\begin{otherlanguage*}{english}"
        + "\\gdef\\lilia@endref{\\end{otherlanguage*}\\global\\let\\lilia@endref\\relax}\\fi\\ignorespaces}\n"
        + "\\def\\lilia@obibitem[#1]#2{\\lilia@bibitem[#1]{#2}\\lilia@ltrref{#2}}\n"
        + "\\def\\lilia@nbibitem#1{\\lilia@bibitem{#1}\\lilia@ltrref{#1}}\n"
        + "\\AtBeginDocument{\\let\\lilia@bibitem\\bibitem"
        + "\\def\\bibitem{\\lilia@endref\\@ifnextchar[\\lilia@obibitem\\lilia@nbibitem}}\n"
        + "\\AddToHook{env/thebibliography/end}{\\lilia@endref}\n"
        + "\\makeatother\n";

    /// <summary>
    /// <c>\liliaLtrRefs{k1,k2}</c>, the references with no Arabic or Hebrew letter, for a right-to-left document's
    /// bibliography (<see cref="RtlLatinReferences"/>); empty when there is none (launch-bot #154, 18 Nov 2026).
    /// </summary>
    public static string LatinReferencesLine(IEnumerable<(string Key, string Text)> references)
    {
        var keys = references
            .Where(r => r.Key.Length > 0 && !r.Key.Any(ch => ch is ',' or '{' or '}' or '\\' or '%' or '#' or ' '))
            .Where(r => !r.Text.Any(IsRightToLeftLetter))
            .Select(r => r.Key).Distinct(StringComparer.Ordinal).ToList();
        return keys.Count == 0 ? "" : "\\liliaLtrRefs{" + string.Join(",", keys) + "}\n";
    }

    /// <summary>All the text a bibliography entry prints: its fields and its formatted text.</summary>
    public static string ReferenceText(BibliographyEntry entry)
    {
        var sb = new StringBuilder(entry.FormattedText ?? "");
        if (entry.Data?.RootElement is { ValueKind: JsonValueKind.Object } data)
            foreach (var field in data.EnumerateObject())
                if (field.Value.ValueKind == JsonValueKind.String) sb.Append(' ').Append(field.Value.GetString());
        return sb.ToString();
    }

    private static bool IsRightToLeftLetter(char ch) =>
        ch is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF';

    private static string PreambleWith(LanguageSpec spec, IReadOnlyList<LanguageSpec> others)
    {
        var sb = new StringBuilder("% Document language: ").Append(spec.Code)
            .Append(", quoting ").Append(string.Join(", ", others.Select(o => o.Code))).Append(" (DocumentLanguage)\n");
        if (spec.Provide)
        {
            sb.Append(@"\usepackage[bidi=basic]{babel}").Append('\n');
            sb.Append(@"\babelprovide[import,main]{").Append(spec.Babel).Append("}\n");
        }
        else
        {
            var options = "shorthands=off,bidi=basic," + (spec.Options is { } o ? o + "," : "") + spec.Babel;
            sb.Append(@"\usepackage[").Append(options).Append("]{babel}\n");
        }
        foreach (var other in others)
            sb.Append(@"\babelprovide[import,onchar=ids fonts]{").Append(other.Babel).Append("}\n");
        if (spec.Setup is { } setup) sb.Append(setup).Append('\n');
        if (spec.Cleveref is { } c && spec.Code != "en") sb.Append(@"\PassOptionsToPackage{").Append(c).Append("}{cleveref}\n");
        return sb.ToString();
    }

    /// <summary>
    /// The names Lilia's theorem environments print in each language (Théorème, Teorema, مبرهنة…):
    /// Lilia declares them itself, so babel does not translate them. English, and anything missing,
    /// keeps Lilia's English names. The proof's name is babel's own (\proofname).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, Dictionary<string, string>> TheoremNamesByLanguage = new Dictionary<string, Dictionary<string, string>>
    {
        ["fr"] = new Dictionary<string, string> { ["theorem"] = "Théorème", ["lemma"] = "Lemme", ["proposition"] = "Proposition", ["corollary"] = "Corollaire", ["definition"] = "Définition", ["example"] = "Exemple", ["remark"] = "Remarque", ["claim"] = "Affirmation", ["assumption"] = "Hypothèse", ["axiom"] = "Axiome", ["conjecture"] = "Conjecture", ["hypothesis"] = "Hypothèse", ["exercise"] = "Exercice", ["problem"] = "Problème", ["question"] = "Question", ["observation"] = "Observation", ["fact"] = "Fait", ["notation"] = "Notation", ["property"] = "Propriété" },
        ["es"] = new Dictionary<string, string> { ["theorem"] = "Teorema", ["lemma"] = "Lema", ["proposition"] = "Proposición", ["corollary"] = "Corolario", ["definition"] = "Definición", ["example"] = "Ejemplo", ["remark"] = "Observación", ["claim"] = "Afirmación", ["assumption"] = "Supuesto", ["axiom"] = "Axioma", ["conjecture"] = "Conjetura", ["hypothesis"] = "Hipótesis", ["exercise"] = "Ejercicio", ["problem"] = "Problema", ["question"] = "Pregunta", ["observation"] = "Observación", ["fact"] = "Hecho", ["notation"] = "Notación", ["property"] = "Propiedad" },
        ["de"] = new Dictionary<string, string> { ["theorem"] = "Satz", ["lemma"] = "Lemma", ["proposition"] = "Proposition", ["corollary"] = "Korollar", ["definition"] = "Definition", ["example"] = "Beispiel", ["remark"] = "Bemerkung", ["claim"] = "Behauptung", ["assumption"] = "Annahme", ["axiom"] = "Axiom", ["conjecture"] = "Vermutung", ["hypothesis"] = "Hypothese", ["exercise"] = "Übung", ["problem"] = "Problem", ["question"] = "Frage", ["observation"] = "Beobachtung", ["fact"] = "Fakt", ["notation"] = "Notation", ["property"] = "Eigenschaft" },
        ["it"] = new Dictionary<string, string> { ["theorem"] = "Teorema", ["lemma"] = "Lemma", ["proposition"] = "Proposizione", ["corollary"] = "Corollario", ["definition"] = "Definizione", ["example"] = "Esempio", ["remark"] = "Osservazione", ["claim"] = "Affermazione", ["assumption"] = "Ipotesi", ["axiom"] = "Assioma", ["conjecture"] = "Congettura", ["hypothesis"] = "Ipotesi", ["exercise"] = "Esercizio", ["problem"] = "Problema", ["question"] = "Domanda", ["observation"] = "Osservazione", ["fact"] = "Fatto", ["notation"] = "Notazione", ["property"] = "Proprietà" },
        ["pt"] = new Dictionary<string, string> { ["theorem"] = "Teorema", ["lemma"] = "Lema", ["proposition"] = "Proposição", ["corollary"] = "Corolário", ["definition"] = "Definição", ["example"] = "Exemplo", ["remark"] = "Observação", ["claim"] = "Afirmação", ["assumption"] = "Suposição", ["axiom"] = "Axioma", ["conjecture"] = "Conjectura", ["hypothesis"] = "Hipótese", ["exercise"] = "Exercício", ["problem"] = "Problema", ["question"] = "Questão", ["observation"] = "Observação", ["fact"] = "Facto", ["notation"] = "Notação", ["property"] = "Propriedade" },
        ["nl"] = new Dictionary<string, string> { ["theorem"] = "Stelling", ["lemma"] = "Lemma", ["proposition"] = "Propositie", ["corollary"] = "Gevolg", ["definition"] = "Definitie", ["example"] = "Voorbeeld", ["remark"] = "Opmerking", ["claim"] = "Bewering", ["assumption"] = "Aanname", ["axiom"] = "Axioma", ["conjecture"] = "Vermoeden", ["hypothesis"] = "Hypothese", ["exercise"] = "Oefening", ["problem"] = "Probleem", ["question"] = "Vraag", ["observation"] = "Observatie", ["fact"] = "Feit", ["notation"] = "Notatie", ["property"] = "Eigenschap" },
        ["pl"] = new Dictionary<string, string> { ["theorem"] = "Twierdzenie", ["lemma"] = "Lemat", ["proposition"] = "Stwierdzenie", ["corollary"] = "Wniosek", ["definition"] = "Definicja", ["example"] = "Przykład", ["remark"] = "Uwaga", ["claim"] = "Teza", ["assumption"] = "Założenie", ["axiom"] = "Aksjomat", ["conjecture"] = "Hipoteza", ["hypothesis"] = "Hipoteza", ["exercise"] = "Ćwiczenie", ["problem"] = "Problem", ["question"] = "Pytanie", ["observation"] = "Obserwacja", ["fact"] = "Fakt", ["notation"] = "Oznaczenie", ["property"] = "Własność" },
        ["sv"] = new Dictionary<string, string> { ["theorem"] = "Sats", ["lemma"] = "Lemma", ["proposition"] = "Proposition", ["corollary"] = "Korollarium", ["definition"] = "Definition", ["example"] = "Exempel", ["remark"] = "Anmärkning", ["claim"] = "Påstående", ["assumption"] = "Antagande", ["axiom"] = "Axiom", ["conjecture"] = "Förmodan", ["hypothesis"] = "Hypotes", ["exercise"] = "Övning", ["problem"] = "Problem", ["question"] = "Fråga", ["observation"] = "Observation", ["fact"] = "Faktum", ["notation"] = "Notation", ["property"] = "Egenskap" },
        ["tr"] = new Dictionary<string, string> { ["theorem"] = "Teorem", ["lemma"] = "Önsav", ["proposition"] = "Önerme", ["corollary"] = "Sonuç", ["definition"] = "Tanım", ["example"] = "Örnek", ["remark"] = "Not", ["claim"] = "İddia", ["assumption"] = "Varsayım", ["axiom"] = "Aksiyom", ["conjecture"] = "Sanı", ["hypothesis"] = "Hipotez", ["exercise"] = "Alıştırma", ["problem"] = "Problem", ["question"] = "Soru", ["observation"] = "Gözlem", ["fact"] = "Olgu", ["notation"] = "Gösterim", ["property"] = "Özellik" },
        ["ru"] = new Dictionary<string, string> { ["theorem"] = "Теорема", ["lemma"] = "Лемма", ["proposition"] = "Предложение", ["corollary"] = "Следствие", ["definition"] = "Определение", ["example"] = "Пример", ["remark"] = "Замечание", ["claim"] = "Утверждение", ["assumption"] = "Предположение", ["axiom"] = "Аксиома", ["conjecture"] = "Гипотеза", ["hypothesis"] = "Гипотеза", ["exercise"] = "Упражнение", ["problem"] = "Задача", ["question"] = "Вопрос", ["observation"] = "Наблюдение", ["fact"] = "Факт", ["notation"] = "Обозначение", ["property"] = "Свойство" },
        ["el"] = new Dictionary<string, string> { ["theorem"] = "Θεώρημα", ["lemma"] = "Λήμμα", ["proposition"] = "Πρόταση", ["corollary"] = "Πόρισμα", ["definition"] = "Ορισμός", ["example"] = "Παράδειγμα", ["remark"] = "Παρατήρηση", ["claim"] = "Ισχυρισμός", ["assumption"] = "Υπόθεση", ["axiom"] = "Αξίωμα", ["conjecture"] = "Εικασία", ["hypothesis"] = "Υπόθεση", ["exercise"] = "Άσκηση", ["problem"] = "Πρόβλημα", ["question"] = "Ερώτηση", ["observation"] = "Παρατήρηση", ["fact"] = "Γεγονός", ["notation"] = "Συμβολισμός", ["property"] = "Ιδιότητα" },
        ["ar"] = new Dictionary<string, string> { ["theorem"] = "مبرهنة", ["lemma"] = "تمهيدية", ["proposition"] = "قضية", ["corollary"] = "نتيجة", ["definition"] = "تعريف", ["example"] = "مثال", ["remark"] = "ملاحظة", ["claim"] = "ادعاء", ["assumption"] = "افتراض", ["axiom"] = "مسلّمة", ["conjecture"] = "حدسية", ["hypothesis"] = "فرضية", ["exercise"] = "تمرين", ["problem"] = "مسألة", ["question"] = "سؤال", ["observation"] = "ملاحظة", ["fact"] = "حقيقة", ["notation"] = "ترميز", ["property"] = "خاصية" },
        ["fa"] = new Dictionary<string, string> { ["theorem"] = "قضیه", ["lemma"] = "لم", ["proposition"] = "گزاره", ["corollary"] = "نتیجه", ["definition"] = "تعریف", ["example"] = "مثال", ["remark"] = "تذکر", ["claim"] = "ادعا", ["assumption"] = "فرض", ["axiom"] = "اصل موضوع", ["conjecture"] = "حدس", ["hypothesis"] = "فرضیه", ["exercise"] = "تمرین", ["problem"] = "مسئله", ["question"] = "پرسش", ["observation"] = "مشاهده", ["fact"] = "واقعیت", ["notation"] = "نمادگذاری", ["property"] = "ویژگی" },
        ["he"] = new Dictionary<string, string> { ["theorem"] = "משפט", ["lemma"] = "למה", ["proposition"] = "טענה", ["corollary"] = "מסקנה", ["definition"] = "הגדרה", ["example"] = "דוגמה", ["remark"] = "הערה", ["claim"] = "טענה", ["assumption"] = "הנחה", ["axiom"] = "אקסיומה", ["conjecture"] = "השערה", ["hypothesis"] = "השערה", ["exercise"] = "תרגיל", ["problem"] = "בעיה", ["question"] = "שאלה", ["observation"] = "תצפית", ["fact"] = "עובדה", ["notation"] = "סימון", ["property"] = "תכונה" },
        ["zh"] = new Dictionary<string, string> { ["theorem"] = "定理", ["lemma"] = "引理", ["proposition"] = "命题", ["corollary"] = "推论", ["definition"] = "定义", ["example"] = "例", ["remark"] = "注", ["claim"] = "断言", ["assumption"] = "假设", ["axiom"] = "公理", ["conjecture"] = "猜想", ["hypothesis"] = "假说", ["exercise"] = "练习", ["problem"] = "问题", ["question"] = "提问", ["observation"] = "观察", ["fact"] = "事实", ["notation"] = "记号", ["property"] = "性质" },
        ["ja"] = new Dictionary<string, string> { ["theorem"] = "定理", ["lemma"] = "補題", ["proposition"] = "命題", ["corollary"] = "系", ["definition"] = "定義", ["example"] = "例", ["remark"] = "注意", ["claim"] = "主張", ["assumption"] = "仮定", ["axiom"] = "公理", ["conjecture"] = "予想", ["hypothesis"] = "仮説", ["exercise"] = "演習", ["problem"] = "問題", ["question"] = "質問", ["observation"] = "観察", ["fact"] = "事実", ["notation"] = "記法", ["property"] = "性質" },
        ["ko"] = new Dictionary<string, string> { ["theorem"] = "정리", ["lemma"] = "보조정리", ["proposition"] = "명제", ["corollary"] = "따름정리", ["definition"] = "정의", ["example"] = "예", ["remark"] = "비고", ["claim"] = "주장", ["assumption"] = "가정", ["axiom"] = "공리", ["conjecture"] = "추측", ["hypothesis"] = "가설", ["exercise"] = "연습문제", ["problem"] = "문제", ["question"] = "질문", ["observation"] = "관찰", ["fact"] = "사실", ["notation"] = "표기법", ["property"] = "성질" },
    };

    /// <summary>
    /// The words babel prints for each language (its .ini files' abstract, figure, table, ref and contents; Lilia's
    /// own choices where the preamble changes them: French "Tableau", Spanish "Tabla" by es-tabla), and the
    /// caption's separator (babel-french's " – "). For formats babel does not typeset: the Word export printed
    /// "Abstract", "Table 1:" and "References" in French, German, Chinese and Arabic documents whose PDF
    /// translated them (17 Nov 2026, launch-bot #156). English, and anything missing, keeps the English words.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, LanguageNames> NamesByLanguage = new Dictionary<string, LanguageNames>(StringComparer.OrdinalIgnoreCase)
    {
        ["fr"] = new("Résumé", "Figure", "Tableau", "Références", "Table des matières", " – "),
        ["de"] = new("Zusammenfassung", "Abbildung", "Tabelle", "Literatur", "Inhaltsverzeichnis"),
        ["es"] = new("Resumen", "Figura", "Tabla", "Referencias", "Índice"),
        ["it"] = new("Sommario", "Figura", "Tabella", "Riferimenti bibliografici", "Indice"),
        ["pt"] = new("Resumo", "Figura", "Tabela", "Referências", "Índice"),
        ["nl"] = new("Samenvatting", "Figuur", "Tabel", "Referenties", "Inhoudsopgave"),
        ["pl"] = new("Streszczenie", "Rysunek", "Tablica", "Literatura", "Spis treści"),
        ["sv"] = new("Sammanfattning", "Figur", "Tabell", "Referenser", "Innehåll"),
        ["tr"] = new("Özet", "Şekil", "Tablo", "Kaynaklar", "İçindekiler"),
        ["ru"] = new("Аннотация", "Рис.", "Таблица", "Список литературы", "Содержание"),
        ["el"] = new("Περίληψη", "Σχήμα", "Πίνακας", "Αναφορές", "Περιεχόμενα"),
        ["ar"] = new("ملخص", "شكل", "جدول", "المراجع", "المحتويات"),
        ["fa"] = new("چکیده", "شکل", "جدول", "مرجع‌ها", "فهرست"),
        ["he"] = new("תקציר", "איור", "טבלה", "מקורות", "תוכן העניינים"),
        ["zh"] = new("摘要", "图", "表", "参考文献", "目录"),
        ["ja"] = new("概要", "図", "表", "参考文献", "目次"),
        ["ko"] = new("요 약", "그림", "표", "참고 문헌", "차 례"),
    };

    /// <summary>The words for <paramref name="spec"/>, English when it has none (launch-bot #156).</summary>
    public static LanguageNames Names(LanguageSpec? spec) =>
        spec is not null && NamesByLanguage.TryGetValue(spec.Code, out var names) ? names : LanguageNames.English;

    /// <summary>The theorem names for <paramref name="spec"/>, or null to keep Lilia's English ones.</summary>
    public static IReadOnlyDictionary<string, string>? TheoremNames(LanguageSpec? spec) =>
        spec is not null && TheoremNamesByLanguage.TryGetValue(spec.Code, out var names) ? names : null;

    /// <summary>The faces the script needs, after fontspec and xeCJK are loaded; for a right-to-left
    /// language also <see cref="LeftToRightNumbers"/> (Lilia's packages, siunitx among them, are loaded by then).</summary>
    public static string Fonts(LanguageSpec spec) =>
        (spec.Fonts is { } f ? f + "\n" : "") + (spec.Rtl ? LeftToRightNumbers : "");

    /// <summary>
    /// Numbers in a table's decimal-aligned columns (siunitx's S) read left to right in a right-to-left
    /// document: siunitx sets the integer part, the marker and the decimals as separate pieces, which
    /// the paragraph's direction laid out backwards (17.8 read 8.17, the user's review of 19 Oct).
    /// LuaTeX's \textdir at the start of each such cell. siunitx's internal names: guarded, so a
    /// version without them changes nothing rather than failing. A column's head is text in that same
    /// cell: it goes back to right to left (\liliaTableHead), or its letters print backwards.
    /// </summary>
    public const string LeftToRightNumbers = @"\ExplSyntaxOn
\cs_if_exist:NT \__siunitx_table_collect_begin: { \tl_put_left:Nn \__siunitx_table_collect_begin: { \textdir TLT } }
\cs_if_exist:NT \__siunitx_table_direct_begin: { \tl_put_left:Nn \__siunitx_table_direct_begin: { \textdir TLT } }
\ExplSyntaxOff
\providecommand{\liliaTableHead}[1]{#1}
\AtBeginDocument{\let\liliaTableHeadInline\liliaTableHead\renewcommand{\liliaTableHead}[1]{{\textdir TRT\liliaTableHeadInline{#1}}}}
";

    /// <summary>The engine the language needs at least: compiling with less would lose its letters.</summary>
    public static LatexEngine AtLeast(LatexEngine engine, LanguageSpec spec) => spec.Engine > engine ? spec.Engine : engine;

    /// <summary>What a document's language asks of its compile.</summary>
    /// <param name="Preamble">Before Lilia's packages.</param>
    /// <param name="Fonts">After the engine addendum.</param>
    public sealed record Plan(LanguageSpec? Spec, LatexEngine Engine, bool Cjk, string Preamble, string Fonts);

    /// <summary>
    /// The language's part of a compile: its lines, and the engine and CJK setup it needs on top of
    /// <paramref name="engine"/> and <paramref name="hasCjk"/>. Nothing when the document chose its
    /// language itself (<see cref="OwnChoice"/>).
    /// </summary>
    public static Plan PlanFor(Document doc, string? importedPackages, LatexEngine engine, bool hasCjk)
    {
        // Cyrillic (or unmapped Greek) anywhere in a document read as a Latin-script language: LuaLaTeX and its Unicode
        // faces, or pdflatex stops at the first letter (the launch bot's Rostov notes, 21 Nov 2026; UnicodeFacesText).
        // Here as well as in EngineDetector, so the exported .tex (LaTeXExportService) gets the faces too.
        if (engine == LatexEngine.Pdflatex && !hasCjk && UnicodeFacesText.Contains(doc)) engine = LatexEngine.Lualatex;
        if (OwnChoice(doc, importedPackages)) return new Plan(null, engine, hasCjk, "", "");
        var spec = For(doc);
        var others = SecondScripts(doc, spec);
        if (others.Count == 0)
            return new Plan(spec, AtLeast(engine, spec), hasCjk || spec.Cjk, Preamble(spec), Fonts(spec));
        // Babel's bidi=basic is LuaLaTeX's: the second language raises the engine to it.
        var withOthers = others.Aggregate(AtLeast(engine, spec), AtLeast);
        return new Plan(spec, withOthers, hasCjk || spec.Cjk, Preamble(spec, others),
            Fonts(spec) + string.Concat(others.Select(o => o.Fonts is { } f ? f + "\n" : "")));
    }

    /// <summary>
    /// The right-to-left languages whose letters appear in a document typeset in another language
    /// (MCP-120, retested 14 Nov): an English paper quoting <c>\foreignlanguage{arabic}{مرحبا}</c> loaded
    /// no language package, so the command was unknown, "arabic" printed and pdflatex dropped the
    /// letters. Such a language is loaded the way a right-to-left document loads English for its
    /// Latin runs: switched on by its own letters (onchar), in its own face. Not for a CJK document
    /// (XeLaTeX, where babel's bidi=basic does not run) nor a right-to-left one (it has its own).
    /// The whole text is read, not the language guess's first 20,000 characters: one quotation is enough.
    /// </summary>
    public static IReadOnlyList<LanguageSpec> SecondScripts(Document doc, LanguageSpec main)
    {
        if (main.Rtl || main.Cjk) return Array.Empty<LanguageSpec>();
        bool arabic = false, hebrew = false;
        var sb = new StringBuilder(doc.Title ?? "");
        foreach (var b in doc.Blocks ?? new List<Block>())
            if (b.Type is not ("code" or "equation" or "embed")) Collect(b.Content.RootElement, sb);
        foreach (var ch in sb.ToString())
        {
            if (ch is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF') arabic = true;
            else if (ch is >= '\u05D0' and <= '\u05EA') hebrew = true;
            if (arabic && hebrew) break;
        }
        var found = new List<LanguageSpec>();
        if (arabic) found.Add(Specs["ar"]);
        if (hebrew) found.Add(Specs["he"]);
        return found;
    }

    // ── Detection ──────────────────────────────────────────────────────────

    /// <summary>Content fields that hold code or identifiers, not prose.</summary>
    private static readonly HashSet<string> NotProse = new(StringComparer.OrdinalIgnoreCase)
    {
        "latex", "source", "code", "src", "label", "language", "url", "href", "citeKey", "key", "id",
        "kind", "type", "mode", "equationMode", "lml", "alt", "style", "theme",
        // Settings, not words (6 Nov 2026: a list's "default" spacing and "number" format were read as prose).
        "spacing", "labelFormat", "placement", "align", "columnAlign", "columnWidth", "width", "height",
        "size", "color", "format", "variant", "status", "numbering",
    };

    // An id or a hash (an image's assetId d807e00e-53d0-…): its hex letters were read as words, and "e" and
    // "a" counted as Portuguese, so an English document printed its date in Portuguese (launch bot issue 8).
    private static readonly Regex IdLike = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}$|^[0-9a-fA-F]{12,}$", RegexOptions.Compiled);

    private const int MaxChars = 20_000;

    /// <summary>The document's prose: its title and the text of its blocks, without code or maths.</summary>
    public static string Prose(Document doc) =>
        Prose(doc.Title, (doc.Blocks ?? new List<Block>()).OrderBy(b => b.SortOrder).Select(b => (b.Type, b.Content.RootElement)));

    /// <summary>The prose of a title and blocks given as type and content.</summary>
    public static string Prose(string? title, IEnumerable<(string Type, JsonElement Content)> blocks)
    {
        var sb = new StringBuilder(title ?? "").Append('\n');
        foreach (var (type, content) in blocks)
        {
            if (type is "code" or "equation" or "embed") continue;
            Collect(content, sb);
            if (sb.Length > MaxChars) break;
        }
        // Inline maths and commands are not language.
        return Regex.Replace(sb.ToString(), @"\$[^$]*\$|\\[A-Za-z]+\*?(\[[^\]]*\])?", " ");
    }

    private static void Collect(JsonElement e, StringBuilder sb)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                var text = e.GetString() ?? "";
                if (!IdLike.IsMatch(text)) sb.Append(text).Append('\n');
                break;
            case JsonValueKind.Array: foreach (var x in e.EnumerateArray()) Collect(x, sb); break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                    if (!NotProse.Contains(p.Name) && !p.Name.EndsWith("Id", StringComparison.Ordinal)) Collect(p.Value, sb);
                break;
        }
    }

    public static string Detect(Document doc) => Detect(Prose(doc));

    // The most frequent short words of each Latin-script language: distinctive between them.
    private static readonly Dictionary<string, HashSet<string>> Stopwords = new()
    {
        ["en"] = Words("the of and to in is that for it with as was on are be this by from or which an not have"),
        ["fr"] = Words("le la les des du de et est un une que qui dans pour pas sur au aux ce cette sont avec par il elle nous"),
        ["es"] = Words("el la los las de del y que en un una es por con para no se su al lo como más pero sus"),
        ["de"] = Words("der die das und ist nicht zu den von mit sich des auf für im dem ein eine auch es an werden"),
        ["it"] = Words("il lo la gli le di e che un una per non è con del della dei sono nel alla si da"),
        ["pt"] = Words("o a os as de e que do da em um uma para com não por se dos das no na mais ao"),
        ["nl"] = Words("de het een en van is dat op te in niet zijn voor met die er aan ook als bij"),
        ["pl"] = Words("i w na nie z do się jest że to o jak ale po co od przez dla jego tak"),
        ["sv"] = Words("och att det som en på är av för med till den inte har de om ett var jag"),
        ["tr"] = Words("ve bir bu da de için ile olarak çok daha gibi olan en ne var ama kadar"),
    };

    private static HashSet<string> Words(string s) => new(s.Split(' '), StringComparer.Ordinal);

    /// <summary>
    /// Whether Arabic-script text reads as Persian (12 Dec 2026): Persian writes ی and ک (U+06CC, U+06A9) where Arabic
    /// writes ي and ك, and has four letters Arabic lacks (پ چ ژ گ). Conservative: Arabic stays Arabic with a Persian name
    /// or two in it. Persian when its yeh and keheh clearly outnumber Arabic's (at least 3, and twice as many), or when the
    /// four letters make at least 1% of the Arabic-script letters (Persian typed on an Arabic keyboard). Urdu shares those
    /// letters and has its own (ٹ ڈ ڑ ں ے): a text with them is not called Persian; Lilia has no Urdu and prints it as Arabic.
    /// </summary>
    internal static bool PersianLetters(string text)
    {
        int script = 0, own = 0, yehKeheh = 0, arabicYehKaf = 0, urdu = 0;
        foreach (var ch in text)
        {
            if (ch is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\uFB50' and <= '\uFEFF' && char.IsLetter(ch)) script++;
            switch (ch)
            {
                case '\u067E' or '\u0686' or '\u0698' or '\u06AF': own++; break;            // پ چ ژ گ
                case '\u06CC' or '\u06A9': yehKeheh++; break;                               // ی ک
                case '\u064A' or '\u0643': arabicYehKaf++; break;                           // ي ك
                case '\u0679' or '\u0688' or '\u0691' or '\u06BA' or '\u06D2': urdu++; break; // ٹ ڈ ڑ ں ے
            }
        }
        if (script == 0 || urdu > script * 0.005) return false;
        return (yehKeheh >= 3 && yehKeheh >= arabicYehKaf * 2) || (own >= 3 && own >= script * 0.01);
    }

    /// <summary>
    /// The language <paramref name="text"/> is written in, as a code of <see cref="Specs"/>; "en" when
    /// there is too little text or no clear winner. Scripts first (Arabic or Persian, Hebrew, kana, Hangul, Han,
    /// Cyrillic, Greek), then the share of each Latin language's most frequent words.
    /// </summary>
    public static string Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "en";
        if (text.Length > MaxChars) text = text[..MaxChars];
        int letters = 0, arabic = 0, hebrew = 0, kana = 0, hangul = 0, han = 0, cyrillic = 0, greek = 0;
        foreach (var ch in text)
        {
            if (!char.IsLetter(ch)) continue;
            letters++;
            switch (ch)
            {
                case >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\uFB50' and <= '\uFEFF': arabic++; break;
                case >= '\u0590' and <= '\u05FF': hebrew++; break;
                case >= '\u3040' and <= '\u30FF': kana++; break;
                case >= '\uAC00' and <= '\uD7AF' or >= '\u1100' and <= '\u11FF': hangul++; break;
                case >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF': han++; break;
                case >= '\u0400' and <= '\u04FF': cyrillic++; break;
                case >= '\u0370' and <= '\u03FF' or >= '\u1F00' and <= '\u1FFF': greek++; break;
            }
        }
        if (letters < 10) return "en";
        bool Most(int n) => n > letters * 0.3;
        if (Most(arabic)) return PersianLetters(text) ? "fa" : "ar";
        if (Most(hebrew)) return "he";
        if (kana > 0 && Most(kana + han)) return "ja";
        if (Most(hangul)) return "ko";
        if (Most(han)) return "zh";
        if (Most(cyrillic)) return "ru";
        if (Most(greek)) return "el";
        if (letters < 40) return "en";

        // One letter is no evidence: "a", "e", "o", "y", "i" are words in several languages, and labels,
        // variables and list markers ("Bullet A") are full of them.
        var words = Regex.Matches(text.ToLowerInvariant(), @"\p{L}{2,}").Select(m => m.Value).ToList();
        if (words.Count < 12) return "en";
        var scores = Stopwords.ToDictionary(kv => kv.Key, kv => words.Count(kv.Value.Contains));
        var ranked = scores.OrderByDescending(kv => kv.Value).ToList();
        var (best, top) = (ranked[0].Key, ranked[0].Value);
        var second = ranked[1].Value;
        // A clear winner: a real share of the words, and well ahead of the next language.
        if (top >= 3 && top >= words.Count * 0.08 && top >= second * 1.5) return best;
        return "en";
    }
}

using System.Text.RegularExpressions;
using System.Text;

namespace Lilia.Engines.Publishers;

/// <summary>
/// Publisher classes (25 Oct 2026, publisher templates phase 1): acmart, IEEEtran, elsarticle, llncs.
/// The owner's requirement: "Visual blocks are an editing surface; LaTeX remains the source of truth";
/// an author picks a venue and gets a compilable, submission-ready project in the publisher's own class.
///
/// <para>What changes for these classes, measured by compiling a full document in each (25 Oct):</para>
/// <list type="bullet">
/// <item><b>No layout of Lilia's own</b>: no margins, spacing, headers, columns or pagination policy
/// (placeins' <c>[section]</c> redefines <c>\section</c>, which acmart refuses). The class decides.</item>
/// <item><b>A slimmer package list</b>: no <c>lmodern</c> (it replaced ACM's and IEEE's fonts), no
/// <c>parskip</c>; acmart brings its own maths fonts (newtx), so <c>amssymb</c>/<c>amsfonts</c> clashed
/// (<c>\Bbbk</c> already defined); llncs defines <c>proof</c>, so amsthm's is cleared first.</item>
/// <item><b>Theorems the class already defines</b> are left to it (llncs defines theorem, lemma…):
/// <see cref="LaTeXPreamble.TheoremEnvironmentsFor"/> guards them.</item>
/// <item><b>Front matter in the class's own shape</b>: acmart wants the abstract and keywords before
/// <c>\maketitle</c>; elsarticle a <c>frontmatter</c> environment with one <c>\author</c> each and no
/// <c>\maketitle</c>; llncs <c>\institute</c> and keywords inside the abstract; IEEEtran author blocks.</item>
/// <item><b>The publisher's bibliography style</b> on export.</item>
/// </list>
/// </summary>
public static class PublisherClasses
{
    /// <summary>
    /// The rules above, as a version a submission's manifest records: a change to the packages a
    /// publisher document loads changes it. Phase 2's package whitelist replaces it.
    /// </summary>
    public const string PackagePolicyVersion = "lilia-publisher-2026-10-25b; " + PublisherPackages.AcmListVersion;

    // Phase 2 (25 Oct 2026): revtex4-2 (APS, AIP), amsart (AMS), and IOP's iopjournal and SIAM's
    // siamart251216, which are not in TeX Live: installed unchanged in TEXMFLOCAL from IOP's and
    // SIAM's sites (SOURCE.txt beside their docs). SIAM names the class by its release date.
    private static readonly string[] Names = ["acmart", "IEEEtran", "elsarticle", "llncs", "revtex4-2", "amsart", "iopjournal", "siamart251216"];

    /// <summary>The class's canonical spelling when it is a publisher class, else null.</summary>
    public static string? Canonical(string? cls) =>
        cls is null ? null : Names.FirstOrDefault(n => string.Equals(n, cls.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool Is(string? cls) => Canonical(cls) is not null;

    /// <summary>The import's mark on an author line from \curraddr (PublisherFrontMatterReader.CurrentAddress).</summary>
    private const string CurrentAddressMark = "Current address: ";

    /// <summary>The import's mark on an author line from amsart's \urladdr (PublisherFrontMatterReader.UrlAddress).</summary>
    private const string UrlAddressMark = "URL: ";

    private static readonly System.Text.RegularExpressions.Regex AmsFrontLine = new(
        @"^\\(?:subjclass(?:\[[^\]]*\])?|dedicatory)\s*\{(?:[^{}]|\{[^{}]*\})*\}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TitleThanks = new(
        @"\s*\\thanks\{(?:[^{}]|\{[^{}]*\})*\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// acmart's, REVTeX's and amsart's short title, <c>\title[short]{full}</c> (the running head): from the Title block's
    /// titleRunning, which llncs writes as \titlerunning. It was dropped on import (launch-bot #246, 19 Nov 2026).
    /// </summary>
    private static readonly Regex RevtexFrontLine = new(@"^\\preprint\s*\{(?:[^{}]|\{[^{}]*\})*\}$", RegexOptions.Compiled);

    private static string ShortTitle(string? titleRunning, Func<string, string> escape) =>
        string.IsNullOrWhiteSpace(titleRunning) ? "" : "[" + escape(titleRunning.Trim()) + "]";

    /// <summary>Every publisher class, as stored on a document.</summary>
    public static IReadOnlyList<string> All => Names;

    /// <summary>The bibliography style each publisher requires.</summary>
    public static string? BibliographyStyle(string? cls) => Canonical(cls) switch
    {
        "acmart" => "ACM-Reference-Format",
        "IEEEtran" => "IEEEtran",
        "elsarticle" => "elsarticle-num",
        "llncs" => "splncs04",
        // APS; an AIP profile sets aipnum4-2 (PublisherProfiles).
        "revtex4-2" => "apsrev4-2",
        "amsart" => "amsplain",
        "iopjournal" => "iopart-num",
        "siamart251216" => "siamplain",
        _ => null,
    };

    /// <summary>
    /// Whether the style file may go into a submission ZIP on its own. SIAM's macros may be
    /// distributed only as the whole set, so a SIAM ZIP carries the compiled .bbl, not siamplain.bst.
    /// </summary>
    public static bool MayShipStyle(string style) => style != "siamplain";

    /// <summary>Lilia's package list, slimmed for a publisher class (see the class summary).</summary>
    public static string Packages(string packages, string cls)
    {
        var c = Canonical(cls);
        if (c is null) return packages;
        var s = packages;
        s = Drop(s, @"\usepackage{lmodern}");
        s = Drop(s, @"\usepackage{parskip}");
        // Lilia's blue links are not the publisher's: acmart sets its own; the others get plain links
        // (without either, hyperref draws coloured boxes around every link).
        // IEEE Xplore accepts no links or bookmarks ("PDF Specification for IEEE Xplore" 4.02): hyperref's
        // draft mode makes neither, and \ref, \cite and \cref still print.
        s = s.Replace(@"\PassOptionsToPackage{colorlinks=true,linkcolor=blue,citecolor=blue,urlcolor=blue}{hyperref}",
            c switch
            {
                "acmart" => "% acmart sets the links' look itself.",
                "IEEEtran" => @"\PassOptionsToPackage{draft}{hyperref}",
                _ => @"\PassOptionsToPackage{hidelinks}{hyperref}",
            });
        const string ams = @"\usepackage{amsmath,amssymb,amsfonts,amsthm}";
        s = c switch
        {
            // newtx (loaded by acmart) defines the AMS symbols; acmart loads amsthm itself.
            "acmart" => s.Replace(ams, @"\usepackage{amsmath}"),
            // llncs defines proof (and theorem…); amsthm's \proof would be "already defined".
            "llncs" => s.Replace(ams, "\\let\\proof\\relax\n\\let\\endproof\\relax\n" + ams),
            // siamart loads ntheorem (theorem, proof…) and amsmath[leqno]: amsthm would clash with ntheorem.
            "siamart251216" => s.Replace(ams, @"\usepackage{amsmath,amssymb,amsfonts}"),
            // REVTeX defines longtable* at \begin{document}, then caption loads ltcaption, which defines it
            // again ("Command \longtable* already defined"). Clearing REVTeX's just before ltcaption loads
            // keeps caption's long-table captions working (skipping ltcaption breaks \caption there).
            "revtex4-2" => s.TrimEnd() + "\n\\AddToHook{package/ltcaption/before}{"
                + "\\expandafter\\let\\csname longtable*\\endcsname\\relax"
                + "\\expandafter\\let\\csname endlongtable*\\endcsname\\relax}\n",
            _ => s,
        };
        // The caption package (Lilia loads it for \captionof and subfigures) doesn't know IEEEtran, llncs or revtex4-2:
        // it warned "Unknown document class" and set its own style, "Fig. 1:" where the class prints "Fig. 1." and IEEE
        // sets "TABLE I" on its own line (launch-bot #136, 17 Nov 2026). Set to each class's own.
        var captionStyle = c switch
        {
            "IEEEtran" => @"\captionsetup{labelsep=period,font=footnotesize}\captionsetup[table]{labelsep=newline,textfont=sc,justification=centering}",
            "llncs" => @"\captionsetup{labelsep=period,labelfont=bf,font=small}",
            "revtex4-2" => @"\captionsetup{labelsep=period}",
            _ => null,
        };
        if (captionStyle is not null && s.Contains(@"\usepackage{subcaption}", StringComparison.Ordinal))
            s = s.Replace(@"\usepackage{subcaption}", @"\usepackage{subcaption}" + "\n" + captionStyle);
        return s;
    }

    /// <summary>
    /// An author's address lines (emails already out) as institution, city and country: one line is the institution;
    /// two, the institution and the country; more, the institution (the rest, joined), the city and the country. What
    /// the connector's set_title authors write (affiliation, city, country), and how a person types an address.
    /// </summary>
    internal static (string Institution, string? City, string? Country) Address(IReadOnlyList<string> lines, Func<string, string> escape) =>
        lines.Count switch
        {
            0 => ("", null, null),
            1 => (escape(lines[0]), null, null),
            2 => (escape(lines[0]), null, escape(lines[1])),
            _ => (string.Join(", ", lines.Take(lines.Count - 2).Select(escape)), escape(lines[^2]), escape(lines[^1])),
        };

    /// <summary>The author's ORCID iD as <c>\orcidlink{…}</c>, or nothing (launch-bot #143 retest, 18 Nov 2026).</summary>
    private static string Orcidlink(TitleAuthor a) =>
        a.Orcid is { Length: > 0 } id && Regex.IsMatch(id, @"^\d{4}-\d{4}-\d{4}-\d{3}[\dXx]$")
            ? $@"\orcidlink{{{id}}}" : "";

    private static string Drop(string s, string line)
    {
        var i = s.IndexOf(line, StringComparison.Ordinal);
        if (i < 0) return s;
        var end = s.IndexOf('\n', i);
        return end < 0 ? s[..i] : s[..i] + s[(end + 1)..];
    }

    /// <summary>
    /// The front matter for a publisher class, in two parts: what goes before <c>\begin{document}</c>, and
    /// what opens the body up to and including the title (and, for these classes, the abstract and
    /// keywords). <paramref name="abstractEnv"/> is a whole <c>\begin{abstract}…\end{abstract}</c>, or null.
    /// <paramref name="escape"/> escapes plain text (names and affiliations come out of the author string
    /// as text: <see cref="TitleAuthors"/>).
    /// </summary>
    public static (string Preamble, string BodyStart) FrontMatter(
        string cls, string title, string? authorText, string? abstractEnv, IReadOnlyList<string> keywords,
        Func<string, string> escape, string titleLatex, string? acmCcs = null, string? acmRights = null,
        string? titleRunning = null, string? authorRunning = null, string? frontExtra = null, string? date = null)
    {
        // An affiliation line that is an email address is the author's email (the title editor's Email
        // field writes it as one): each class gets it in its own command, not as a line of the address.
        var parsed = TitleAuthors.Parse(authorText);
        var authors = parsed.Select(a => a with { Lines = a.Lines.Where(l => !IsEmail(l)).ToList() }).ToList();
        var emailsOf = parsed.Select(a => a.Lines.Where(IsEmail).Select(l => escape(l.Trim())).ToList()).ToList();
        var pre = new StringBuilder();
        var body = new StringBuilder();
        var kw = keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => escape(k.Trim())).ToList();
        string Line(IEnumerable<string> lines, string sep) => string.Join(sep, lines.Select(escape));

        switch (Canonical(cls))
        {
            case "acmart":
                // TAPS (ACM, "LaTeX Best Practices"): rights and bibstrip from the eRights email, and the CCS
                // concepts, as ACM's tools give them (AcmMetadata keeps only those commands).
                if (AcmMetadata.Rights(acmRights).Accepted is { Length: > 0 } rights) pre.Append(rights);
                pre.AppendLine($@"\title{ShortTitle(titleRunning, escape)}{{{titleLatex}}}");
                foreach (var (a, emails) in authors.Zip(emailsOf))
                {
                    pre.AppendLine($@"\author{{{escape(a.Name)}}}");
                    // The author's notes as acmart's \authornote, a mark pointing at an earlier note, and \correspondingauthor,
                    // after the \author they belong to, as in ACM's template: the notes were dropped and the marks left after
                    // \maketitle (launch-bot #239, 19 Nov 2026).
                    foreach (var note in a.Notes) pre.AppendLine($@"\authornote{{{escape(note)}}}");
                    foreach (var mark in a.NoteMarks ?? []) pre.AppendLine(mark.Length > 0 ? $@"\authornotemark[{mark}]" : @"\authornotemark");
                    if (a.Corresponding) pre.AppendLine(@"\correspondingauthor");
                    // The email under the name and the ORCID as acmart's own \orcid, as in ACM's template (launch-bot #219:
                    // the ORCID was lost and the email came after the country). Groups of four, as ACM's template's placeholder
                    // (1234-5678-9012) is (launch-bot #239).
                    if (a.Orcid is { Length: > 0 } orcid && Regex.IsMatch(orcid, @"^\d{4}(?:-[\dXx]{4}){1,3}$"))
                        pre.AppendLine($@"\orcid{{{orcid}}}");
                    foreach (var e in emails) pre.AppendLine($@"\email{{{e}}}");
                    // ACM wants an affiliation per author: the lines under the name, the last one as the
                    // country. acmart stops on an empty \country ("No country present"), so: no lines, no
                    // \affiliation (it compiles); one line, the institution with an unknown country
                    // (\relax: present, prints nothing). The compliance check asks for the country.
                    // Three lines or more: the one before the country is the city (acmart warned "No city" when the
                    // connector's authors gave one: launch-bot #129, #134).
                    if (a.Lines.Count > 0)
                    {
                        var (inst, city, country) = Address(a.Lines, escape);
                        pre.AppendLine($@"\affiliation{{\institution{{{inst}}}" + (city is null ? "" : $@"\city{{{city}}}") + $@"\country{{{country ?? @"\relax"}}}}}");
                    }
                }
                if (AcmMetadata.Ccs(acmCcs).Accepted is { Length: > 0 } ccs) pre.Append(ccs);
                body.AppendLine(@"\begin{document}");
                if (abstractEnv is not null) body.AppendLine(abstractEnv.TrimEnd());
                if (kw.Count > 0) body.AppendLine($@"\keywords{{{string.Join(", ", kw)}}}");
                body.AppendLine(@"\maketitle");
                // The running head's authors (\renewcommand{\shortauthors}{…}), after \maketitle, which sets the default (#219).
                if (!string.IsNullOrWhiteSpace(authorRunning)) body.AppendLine($@"\renewcommand{{\shortauthors}}{{{escape(authorRunning)}}}");
                break;

            case "IEEEtran":
                pre.AppendLine($@"\title{{{titleLatex}}}");
                if (authors.Count > 0)
                    // The email stays a line of the author block, as in IEEE's template.
                    pre.AppendLine(@"\author{" + string.Join("\n\\and\n", authors.Zip(emailsOf).Select(x =>
                    {
                        var lines = x.First.Lines.Select(escape).Concat(x.Second).ToList();
                        return $@"\IEEEauthorblockN{{{escape(x.First.Name)}}}" + (lines.Count > 0 ? $@"\IEEEauthorblockA{{{string.Join(@"\\", lines)}}}" : "");
                    })) + "}");
                else pre.AppendLine(@"\author{}");
                body.AppendLine(@"\begin{document}");
                body.AppendLine(@"\maketitle");
                if (abstractEnv is not null) body.AppendLine(abstractEnv.TrimEnd());
                if (kw.Count > 0) body.AppendLine($@"\begin{{IEEEkeywords}}{string.Join(", ", kw)}\end{{IEEEkeywords}}");
                break;

            case "elsarticle":
                body.AppendLine(@"\begin{document}");
                body.AppendLine(@"\begin{frontmatter}");
                body.AppendLine($@"\title{{{titleLatex}}}");
                foreach (var (a, emails) in authors.Zip(emailsOf))
                {
                    body.AppendLine($@"\author{{{escape(a.Name)}}}");
                    foreach (var e in emails) body.AppendLine($@"\ead{{{e}}}");
                    // organization alone printed with a trailing comma ("Lilia Editor, Paris, France,": launch-bot #134);
                    // one line goes as plain text, more as organization, city and country.
                    if (a.Lines.Count == 1) body.AppendLine($@"\affiliation{{{escape(a.Lines[0])}}}");
                    else if (a.Lines.Count > 1 && Address(a.Lines, escape) is var (org, city, country))
                        body.AppendLine($@"\affiliation{{organization={{{org}}}" + (city is null ? "" : $@", city={{{city}}}") + $@", country={{{country}}}}}");
                }
                if (abstractEnv is not null) body.AppendLine(abstractEnv.TrimEnd());
                if (kw.Count > 0) body.AppendLine($@"\begin{{keyword}}{string.Join(@" \sep ", kw)}\end{{keyword}}");
                body.AppendLine(@"\end{frontmatter}");
                break;

            case "llncs":
            {
                pre.AppendLine($@"\title{{{titleLatex}}}");
                // \institute lists each affiliation once; authors point to theirs with \inst{n}. Emails go
                // under their institute (\email), as in Springer's template.
                var institutes = new List<string>();
                var instEmails = new List<List<string>>();
                var names = new List<string>();
                int Institute(string inst, List<string> emails)
                {
                    var i = institutes.IndexOf(inst);
                    if (i < 0) { institutes.Add(inst); instEmails.Add([]); i = institutes.Count - 1; }
                    instEmails[i].AddRange(emails);
                    return i + 1;
                }
                foreach (var (a, emails) in authors.Zip(emailsOf))
                {
                    var numbers = new List<int>();
                    var escaped = a.Lines.Select(escape).ToList();
                    // Several institutes (\inst{1,2}): a line that is already another author's institute is that one, the rest
                    // one more. "First Institute" + "Second Lab" became one institute "First Institute, Second Lab" (#203).
                    var shared = escaped.Count > 1 ? escaped.Where(institutes.Contains).ToList() : [];
                    if (shared.Count > 0)
                    {
                        numbers.AddRange(shared.Select(s => Institute(s, [])));
                        var rest = escaped.Where(l => !shared.Contains(l)).ToList();
                        if (rest.Count > 0) numbers.Add(Institute(string.Join(", ", rest), []));
                        if (emails.Count > 0) instEmails[numbers[0] - 1].AddRange(emails);
                    }
                    else if (a.Lines.Count > 0 || emails.Count > 0)
                        numbers.Add(Institute(a.Lines.Count > 0 ? Line(a.Lines, ", ") : "", emails));
                    // llncs's own \orcidID after the name (#203: ORCIDs were dropped).
                    var orcid = a.Orcid is { Length: > 0 } id && Regex.IsMatch(id, @"^\d{4}-\d{4}-\d{4}-\d{3}[\dXx]$") ? $@"\orcidID{{{id}}}" : "";
                    names.Add(escape(a.Name) + (numbers.Count > 0 ? $@"\inst{{{string.Join(",", numbers.Distinct())}}}" : "") + orcid);
                }
                pre.AppendLine($@"\author{{{string.Join(@" \and ", names)}}}");
                // Running heads (#203): they printed as body text.
                if (!string.IsNullOrWhiteSpace(titleRunning)) pre.AppendLine($@"\titlerunning{{{escape(titleRunning)}}}");
                if (!string.IsNullOrWhiteSpace(authorRunning)) pre.AppendLine($@"\authorrunning{{{escape(authorRunning)}}}");
                var institutesText = institutes.Select((inst, i) => instEmails[i].Count == 0 ? inst
                    : (inst.Length > 0 ? inst + @"\\ " : "") + $@"\email{{{string.Join(", ", instEmails[i])}}}");
                // llncs prints \inst numbers only with more than one institute; one is fine as is.
                pre.AppendLine(institutes.Count > 0 ? $@"\institute{{{string.Join(@" \and ", institutesText)}}}" : @"\institute{}");
                body.AppendLine(@"\begin{document}");
                body.AppendLine(@"\maketitle");
                if (abstractEnv is not null)
                {
                    var env = abstractEnv.TrimEnd();
                    if (kw.Count > 0)
                        env = env.Replace(@"\end{abstract}", $"\\keywords{{{string.Join(@" \and ", kw)}}}\n\\end{{abstract}}");
                    body.AppendLine(env);
                }
                break;
            }

            case "revtex4-2":
                // REVTeX reads the front matter inside the body, the abstract before \maketitle, and an
                // \affiliation after each \author it belongs to.
                body.AppendLine(@"\begin{document}");
                // The report number (\preprint{APS/123-QED}) before the title, as REVTeX's template writes it; it printed as body
                // text after the title (launch-bot #238, 19 Nov 2026). Only that command, as written.
                foreach (var line in (frontExtra ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                             .Where(l => RevtexFrontLine.IsMatch(l)))
                    body.AppendLine(line);
                body.AppendLine($@"\title{ShortTitle(titleRunning, escape)}{{{titleLatex}}}");
                foreach (var (a, emails) in authors.Zip(emailsOf))
                {
                    // An ORCID as \orcidlink (the paper's orcidlink, or the shim that prints nothing): its number printed
                    // as text (launch-bot #143 retest, 18 Nov 2026).
                    body.AppendLine($@"\author{{{escape(a.Name)}{Orcidlink(a)}}}");
                    // An author's \thanks notes (an imported paper's \thanks and \altaffiliation): they were dropped
                    // (launch-bot #143, 17 Nov 2026).
                    foreach (var note in a.Notes) body.AppendLine($@"\thanks{{{escape(note)}}}");
                    // The author's own REVTeX commands as written (launch-bot #238): \altaffiliation[Also at ]{…} and \homepage
                    // here, \collaboration after the affiliation, where it closes the group of authors before it.
                    var own = a.ClassCommands ?? [];
                    foreach (var c in own.Where(c => !c.StartsWith(@"\collaboration", StringComparison.Ordinal))) body.AppendLine(c);
                    foreach (var e in emails) body.AppendLine($@"\email{{{e}}}");
                    // Lines that are each a whole address (an imported paper's affiliations) are one \affiliation each;
                    // they were merged into one (launch-bot #143 retest, 18 Nov 2026). Institution, city and country
                    // lines (the title editor's) stay one address.
                    if (a.Lines.Count > 1 && a.Lines.All(l => l.Contains(',')))
                        foreach (var l in a.Lines) body.AppendLine($@"\affiliation{{{escape(l)}}}");
                    else if (a.Lines.Count > 0) body.AppendLine($@"\affiliation{{{Line(a.Lines, ", ")}}}");
                    foreach (var c in own.Where(c => c.StartsWith(@"\collaboration", StringComparison.Ordinal))) body.AppendLine(c);
                }
                if (abstractEnv is not null) body.AppendLine(abstractEnv.TrimEnd());
                if (kw.Count > 0) body.AppendLine($@"\keywords{{{string.Join(", ", kw)}}}");
                body.AppendLine(@"\maketitle");
                break;

            case "amsart":
                // amsart: \address per author (lines broken with \\), and the abstract and \keywords
                // before \maketitle, which prints them in the AMS layout.
                {
                    // The paper's own note (funding, a preliminary version) goes after \title in amsart, where it prints as
                    // a first-page footnote; inside \title it would reach the running head (launch-bot #249, 19 Nov 2026).
                    var notes = new List<string>();
                    var bare = TitleThanks.Replace(titleLatex, m => { notes.Add(m.Value.Trim()); return ""; }).Trim();
                    pre.AppendLine($@"\title{ShortTitle(titleRunning, escape)}{{{bare}}}");
                    foreach (var note in notes) pre.AppendLine(note);
                }
                foreach (var (a, emails) in authors.Zip(emailsOf))
                {
                    pre.AppendLine($@"\author{{{escape(a.Name)}}}");
                    // An author's \thanks (affiliations, grants in an imported paper): dropped before (launch-bot #143 retest,
                    // 18 Nov 2026). amsart prints each as a first-page footnote.
                    foreach (var note in a.Notes) pre.AppendLine($@"\thanks{{{escape(note)}}}");
                    // A line marked "Current address:" (an imported \curraddr) is amsart's \curraddr, which prints its own label.
                    var address = a.Lines.Where(l => !l.StartsWith(CurrentAddressMark, StringComparison.Ordinal) && !l.StartsWith(UrlAddressMark, StringComparison.Ordinal)).ToList();
                    if (address.Count > 0) pre.AppendLine($@"\address{{{Line(address, @"\\")}}}");
                    foreach (var current in a.Lines.Where(l => l.StartsWith(CurrentAddressMark, StringComparison.Ordinal)))
                        pre.AppendLine($@"\curraddr{{{escape(current[CurrentAddressMark.Length..])}}}");
                    foreach (var e in emails) pre.AppendLine($@"\email{{{e}}}");
                    // A line marked "URL: " (an imported \urladdr) is amsart's \urladdr, after the email as in AMS's template (4 Dec
                    // 2026: it was lost on import). As typed, ~ included (amsart prints it as a tilde); only TeX's specials escaped.
                    foreach (var url in a.Lines.Where(l => l.StartsWith(UrlAddressMark, StringComparison.Ordinal)))
                        pre.AppendLine($@"\urladdr{{{Regex.Replace(url[UrlAddressMark.Length..].Trim(), @"(?<!\\)([%#&_])", @"\$1")}}}");
                }
                // amsart prints the date (a footnote on the first page) only when given one: an imported \date was dropped.
                if (!string.IsNullOrWhiteSpace(date) && date.Trim() != @"\today") pre.AppendLine($@"\date{{{escape(date.Trim())}}}");
                // The paper's own \subjclass and \dedicatory (launch-bot #243): only those two commands, as written.
                foreach (var line in (frontExtra ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                             .Where(l => AmsFrontLine.IsMatch(l)))
                    pre.AppendLine(line);
                body.AppendLine(@"\begin{document}");
                if (abstractEnv is not null) body.AppendLine(abstractEnv.TrimEnd());
                if (kw.Count > 0) body.AppendLine($@"\keywords{{{string.Join(", ", kw)}}}");
                body.AppendLine(@"\maketitle");
                break;

            case "iopjournal":
            {
                // iopjournal typesets \title, \author and \affil where they stand (no \maketitle): the
                // authors in one line with superscript numbers, one \affil per institution, then
                // keywords and the abstract, as IOP's own template.
                var institutes = new List<string>();
                var names = new List<string>();
                foreach (var a in authors)
                {
                    var inst = a.Lines.Count > 0 ? Line(a.Lines, ", ") : null;
                    var n = 0;
                    if (inst is not null)
                    {
                        var i = institutes.IndexOf(inst);
                        if (i < 0) { institutes.Add(inst); i = institutes.Count - 1; }
                        n = i + 1;
                    }
                    names.Add(escape(a.Name) + (n > 0 ? $"$^{{{n}}}$" : ""));
                }
                body.AppendLine(@"\begin{document}");
                body.AppendLine($@"\title{{{titleLatex}}}");
                var list = names.Count <= 1 ? string.Join("", names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
                body.AppendLine($@"\author{{{list}}}");
                for (var i = 0; i < institutes.Count; i++) body.AppendLine($@"\affil{{$^{{{i + 1}}}${institutes[i]}}}");
                // iopjournal's \email prints one "E-mail:" line where it stands.
                if (emailsOf.SelectMany(e => e).ToList() is { Count: > 0 } all) body.AppendLine($@"\email{{{string.Join(", ", all)}}}");
                if (kw.Count > 0) body.AppendLine($@"\keywords{{{string.Join(", ", kw)}}}");
                if (abstractEnv is not null) body.AppendLine(abstractEnv.TrimEnd());
                break;
            }

            case "siamart251216":
                // SIAM: each author's affiliation in a \thanks, abstract and a keywords environment
                // after \maketitle (SIAM's ex_article.tex).
                pre.AppendLine($@"\title{{{titleLatex}}}");
                if (authors.Count > 0)
                    // The email in the \thanks, in brackets after the address, as SIAM's ex_article.tex.
                    pre.AppendLine(@"\author{" + string.Join("\n\\and ", authors.Zip(emailsOf).Select(x =>
                    {
                        var (a, emails) = x;
                        var mail = emails.Count > 0 ? $@"(\email{{{string.Join("}, \\email{", emails)}}})" : "";
                        var note = string.Join(" ", new[] { a.Lines.Count > 0 ? Line(a.Lines, ", ") : "", mail }.Where(t => t.Length > 0));
                        return escape(a.Name) + (note.Length > 0 ? $@"\thanks{{{note}.}}" : "");
                    })) + "}");
                body.AppendLine(@"\begin{document}");
                body.AppendLine(@"\maketitle");
                if (abstractEnv is not null) body.AppendLine(abstractEnv.TrimEnd());
                if (kw.Count > 0) body.AppendLine($"\\begin{{keywords}}\n{string.Join(", ", kw)}\n\\end{{keywords}}");
                break;

            default:
                throw new ArgumentException($"{cls} is not a publisher class");
        }
        return (pre.ToString(), body.ToString());
    }

    /// <summary>An affiliation line that is an email address (TAPS's \email per author).</summary>
    public static bool IsEmail(string line) =>
        System.Text.RegularExpressions.Regex.IsMatch(line.Trim(), @"^[^\s@{}\\]+@[^\s@{}\\]+\.[^\s@{}\\]+$");

    /// <summary>
    /// A publisher document's LaTeX as it is sent: plain tables (<see cref="PlainTables"/>) and only the
    /// packages its publisher accepts, where it publishes a list (<see cref="PublisherPackages"/>).
    /// <paramref name="everything"/>: the whole project's LaTeX when the body is in other files.
    /// </summary>
    public static string Finish(string latex, string cls, string? everything = null)
    {
        var all = Plain(everything ?? latex, cls);
        // The package check reads the project as sent: pruned the same way, so its positions match.
        return NoBlankRuns(PublisherPackages.KeepAccepted(OnlyUsedShims(Plain(latex, cls), all), cls,
            everything is null ? null : OnlyUsedShims(all, all)));
    }

    // Before \begin{document}: no run of blank lines where shims and packages were taken out.
    private static string NoBlankRuns(string latex) =>
        latex.IndexOf(@"\begin{document}", StringComparison.Ordinal) is var end and > 0
            ? Regex.Replace(latex[..end], @"\n(?:[ \t]*\n){2,}", "\n\n") + latex[end..]
            : latex;

    private static string Plain(string latex, string cls) =>
        PlainColumnBreaks(PlainTables(AllowsMulticol(cls) ? latex : WithoutColumnLayouts(latex)));

    /// <summary>REVTeX refuses multicol ("The multicol package cannot be used with revtex4-2").</summary>
    public static bool AllowsMulticol(string cls) => Canonical(cls) != "revtex4-2";

    /// <summary>
    /// A column layout's text in the page's own columns, where the class refuses multicol: the
    /// <c>\begin{multicols}</c> and <c>\end{multicols}</c> lines go (a column break then moves to the next
    /// column of a two-column page, <see cref="PlainColumnBreaks"/>).
    /// </summary>
    public static string WithoutColumnLayouts(string latex) =>
        Regex.Replace(latex, @"^[ \t]*\\(?:begin\{multicols\*?\}\{\d+\}|end\{multicols\*?\})[ \t]*\r?\n", "", RegexOptions.Multiline);

    // A shim the preamble writes on one line: \providecommand{\name}…, or \@ifundefined{name}{\newenvironment
    // {name}…}, {\newtheorem{name}…} or {\newcommand{\name}…}.
    private static readonly Regex ProvideLine = new(@"^\s*\\providecommand\*?\{?\\(?<name>[A-Za-z@]+)\}?", RegexOptions.Compiled);
    private static readonly Regex IfUndefinedLine = new(
        @"^\s*\\@ifundefined\{[^{}]+\}\{\\(?<kind>newenvironment|newtheorem\*?|newcommand)\{\\?(?<name>[^{}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// The preamble without the shims the document never uses (the helper-command audit, 26 Oct 2026). Lilia
    /// writes the same preamble for every document: commands of CV, beamer, newspaper and journal classes,
    /// 38 theorem environments, its maths shortcuts. A publisher receives only those its LaTeX uses, and
    /// none of Lilia's comments about them. <paramref name="everything"/>: the whole project's LaTeX (the
    /// body may be in other files). A shim used only by another shim goes when that one goes.
    /// </summary>
    public static string OnlyUsedShims(string latex, string everything)
    {
        var start = latex.IndexOf(@"\documentclass", StringComparison.Ordinal);
        var end = latex.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        if (start < 0 || end < start) return latex;
        var lines = latex[start..end].Split('\n').ToList();

        // The shims, each with what using it looks like.
        var shims = new Dictionary<int, Regex>();
        var names = new Dictionary<int, string>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!Balanced(lines[i])) continue;
            if (ProvideLine.Match(lines[i]) is { Success: true } p)
                (names[i], shims[i]) = (p.Groups["name"].Value, new Regex($@"\\{Regex.Escape(p.Groups["name"].Value)}(?![A-Za-z@])"));
            else if (IfUndefinedLine.Match(lines[i]) is { Success: true } u)
                (names[i], shims[i]) = (u.Groups["name"].Value, u.Groups["kind"].Value == "newcommand"
                    ? new Regex($@"\\{Regex.Escape(u.Groups["name"].Value)}(?![A-Za-z@])")
                    : new Regex($@"\\begin\{{{Regex.Escape(u.Groups["name"].Value)}\}}"));
        }

        var dropped = new HashSet<int>();
        for (var changed = true; changed;)
        {
            changed = false;
            // Where a use counts: everything but the shims, and the comments.
            var uses = everything;
            foreach (var i in shims.Keys) uses = uses.Replace(lines[i], "", StringComparison.Ordinal);
            uses = Regex.Replace(uses, @"(?<!\\)%.*$", "", RegexOptions.Multiline);
            foreach (var (i, use) in shims)
            {
                if (dropped.Contains(i)) continue;
                // Used by the document, or by another shim still kept (not one of the same name: the CV
                // \email and the journal \email are not uses of each other).
                if (use.IsMatch(uses) || shims.Keys.Any(k => !dropped.Contains(k) && names[k] != names[i] && use.IsMatch(lines[k]))) continue;
                dropped.Add(i);
                changed = true;
            }
        }

        // A second shim of a name already provided does nothing (\providecommand keeps the first).
        var provided = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in shims.Keys.Order())
            if (!dropped.Contains(i) && !provided.Add(names[i])) dropped.Add(i);

        // Lilia's comments go with them (a whole-line comment; the class's and packages' own lines stay).
        var preamble = string.Join("\n", lines
            .Where((l, i) => !dropped.Contains(i) && !(i > 0 && l.TrimStart().StartsWith('%')))
            .Select(l => l.StartsWith(@"\usepackage", StringComparison.Ordinal) ? Regex.Replace(l, @"\s+(?<!\\)%.*$", "") : l));
        // What is left empty: \makeatletter … \makeatother, \AtBeginDocument{% … }.
        preamble = Regex.Replace(preamble, @"\\makeatletter\n(?:\s*\n)*\\makeatother\n", "");
        preamble = Regex.Replace(preamble, @"\\AtBeginDocument\{%\n\}\n", "");
        preamble = Regex.Replace(preamble, @"\n(?:[ \t]*\n){2,}", "\n\n");
        return latex[..start] + preamble + latex[end..];
    }

    private static bool Balanced(string line)
    {
        var depth = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\') { i++; continue; }
            if (line[i] == '%') break;
            if (line[i] == '{') depth++;
            else if (line[i] == '}' && --depth < 0) return false;
        }
        return depth == 0;
    }

    /// <summary>The column break's definition, as the preamble writes it.</summary>
    internal const string ColumnBreakDefinition =
        @"\providecommand{\liliaColumnBreak}{\ifdefined\columnbreak\columnbreak\else\if@twocolumn\newpage\fi\fi}";

    /// <summary>
    /// The column break block in plain LaTeX (the helper-command audit, 26 Oct 2026): <c>\columnbreak</c>
    /// inside a multi-column layout, the next column in a two-column class, nothing in one column, as
    /// <c>\liliaColumnBreak</c> decided when the document compiled.
    /// </summary>
    public static string PlainColumnBreaks(string latex)
    {
        if (!latex.Contains(@"\liliaColumnBreak", StringComparison.Ordinal)) return latex;
        latex = latex.Replace(ColumnBreakDefinition + "\n", "").Replace(ColumnBreakDefinition, "");
        var sb = new StringBuilder(latex.Length);
        var depth = 0;
        foreach (Match m in Regex.Matches(latex, @"\\begin\{multicols\*?\}|\\end\{multicols\*?\}|\\liliaColumnBreak\b|[^\\]+|\\"))
        {
            var t = m.Value;
            if (t.StartsWith(@"\begin{multicols", StringComparison.Ordinal)) depth++;
            else if (t.StartsWith(@"\end{multicols", StringComparison.Ordinal)) depth = Math.Max(0, depth - 1);
            else if (t == @"\liliaColumnBreak")
            {
                sb.Append(depth > 0 ? @"\columnbreak" : @"\csname if@twocolumn\endcsname\newpage\fi");
                continue;
            }
            sb.Append(t);
        }
        return sb.ToString();
    }

    /// <summary>
    /// A publisher document's tables without Lilia's theme hooks (requirement NFR-3: plain LaTeX a
    /// publisher's system accepts): the <c>\providecommand</c> fallbacks and <c>\liliaFewRows</c> go,
    /// <c>\liliaHeadRow</c> goes, and <c>\liliaTableHead{x}</c> becomes <c>x</c>. A publisher document
    /// never has a theme, so the hooks printed nothing; the PDF is the same.
    /// </summary>
    public static string PlainTables(string latex)
    {
        if (!latex.Contains(@"\lilia", StringComparison.Ordinal)) return latex;
        foreach (var line in new[] { LatexText.HeadRowFallback, LatexText.TableHeadFallback, LatexText.FewRows })
            latex = latex.Replace(line + "\n", "").Replace(line, "");
        latex = latex.Replace(LatexText.HeadRow, "");
        const string head = @"\liliaTableHead{";
        var sb = new StringBuilder(latex.Length);
        var at = 0;
        while (latex.IndexOf(head, at, StringComparison.Ordinal) is var start and >= 0)
        {
            sb.Append(latex, at, start - at);
            // The argument, braces balanced (a cell may hold \textbf{…} or maths), escaped braces skipped.
            var i = start + head.Length;
            var depth = 1;
            for (; i < latex.Length && depth > 0; i++)
            {
                if (latex[i] == '\\') { i++; continue; }
                if (latex[i] == '{') depth++;
                else if (latex[i] == '}') depth--;
            }
            if (depth != 0) { sb.Append(latex, start, latex.Length - start); return sb.ToString(); }
            sb.Append(latex, start + head.Length, i - 1 - (start + head.Length));
            at = i;
        }
        sb.Append(latex, at, latex.Length - at);
        return sb.ToString();
    }
}

using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace Lilia.Import.Services;

/// <summary>
/// Service for exporting documents to DOCX format.
/// </summary>
public class DocxExportService : IDocxExportService
{
    private readonly ILatexToOmmlConverter? _latexToOmmlConverter;
    private readonly IEquationImageRenderer? _equationImageRenderer;
    private readonly IImportTelemetrySink _telemetry;

    public DocxExportService()
    {
        _latexToOmmlConverter = null;
        _equationImageRenderer = null;
        _telemetry = new NoopImportTelemetrySink();
    }

    public DocxExportService(ILatexToOmmlConverter latexToOmmlConverter,
        IEquationImageRenderer? equationImageRenderer = null,
        IImportTelemetrySink? telemetry = null)
    {
        _latexToOmmlConverter = latexToOmmlConverter;
        _equationImageRenderer = equationImageRenderer;
        _telemetry = telemetry ?? new NoopImportTelemetrySink();
    }

    /// <inheritdoc />
    public async Task<byte[]> ExportAsync(ExportDocument document, ExportOptions? options = null)
    {
        options ??= ExportOptions.Default;

        using var ms = new MemoryStream();
        using (var wordDoc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            // Add main document part
            var mainPart = wordDoc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            // Add styles
            AddStyles(mainPart, document);

            // Add numbering for lists
            AddNumberingDefinitions(mainPart);

            NumberCaptions(document.Blocks);

            // Convert blocks to DOCX elements
            var sawBibliography = false;
            foreach (var element in ImpliedTitle(document))
                body.AppendChild(element);

            foreach (var block in document.Blocks)
            {
                if (string.Equals(block.Type, "bibliography", StringComparison.OrdinalIgnoreCase))
                    sawBibliography = true;

                // A footnote is a Word footnote, its mark on the paragraph before it (MCP-102: it
                // printed as a free-standing "*text" paragraph).
                if (string.Equals(block.Type, "footnote", StringComparison.OrdinalIgnoreCase))
                {
                    AppendFootnote(block, mainPart, body);
                    continue;
                }

                var elements = await ConvertBlock(block, mainPart, options, document);
                foreach (var element in elements)
                {
                    body.AppendChild(element);
                    // A \footnote in its prose becomes a Word footnote, numbered in the order the notes come
                    // (17 Nov 2026, launch-bot #157).
                    AddPendingFootnotes(element, mainPart);
                    // A link in its prose becomes a Word hyperlink (launch-bot #198).
                    AddPendingLinks(element, mainPart);
                }
            }

            // A document can carry references without carrying a block that says
            // where to put them. The LaTeX export emits \bibliography whenever
            // there is at least one entry, block or no block, and Word should not
            // be the format that quietly loses them.
            if (!sawBibliography
                && options.IncludeBibliography
                && document.Bibliography is { Count: > 0 })
            {
                foreach (var element in ConvertBibliography(options, document))
                {
                    body.AppendChild(element);
                }
            }

            // Add section properties (page setup)
            var sectionProps = new SectionProperties();
            var pageSize = new PageSize
            {
                Width = options.PageWidth,
                Height = options.PageHeight
            };
            var pageMargin = new PageMargin
            {
                Top = options.MarginTop,
                Right = options.MarginRight,
                Bottom = options.MarginBottom,
                Left = options.MarginLeft
            };
            sectionProps.Append(pageSize);
            sectionProps.Append(pageMargin);

            // Multi-column layout — honours ExportDocument.Columns and
            // BalancedColumns (EqualWidth → whether Word auto-distributes width).
            if (document.Columns >= 2)
            {
                // Equal columns with a gap. EqualWidth followed BalancedColumns, so an unbalanced
                // two-column paper asked for unequal columns and defined none (MCP-105).
                sectionProps.Append(new Columns
                {
                    ColumnCount = (short)Math.Min(document.Columns, 3),
                    EqualWidth = true,
                    Space = "567",
                    Separator = false,
                });
            }

            AddHeaderFooter(mainPart, sectionProps, document);
            body.AppendChild(sectionProps);
            if (document.Rtl) MarkRightToLeft(mainPart);
            SchemaOrder(mainPart);

            // Set document properties
            if (!string.IsNullOrEmpty(document.Title))
            {
                wordDoc.PackageProperties.Title = document.Title;
            }
            if (!string.IsNullOrEmpty(document.Author))
            {
                wordDoc.PackageProperties.Creator = document.Author;
            }

            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private void AddStyles(MainDocumentPart mainPart, ExportDocument document)
    {
        var stylesPart = mainPart.AddNewPart<StyleDefinitionsPart>();
        var styles = new Styles();

        // The document's language, so Word spell-checks and lays it out as such: Latin, Cyrillic and Greek
        // text in w:val, Chinese, Japanese and Korean in w:eastAsia, Arabic, Persian and Hebrew in w:bidi (17 Nov 2026,
        // launch-bot #155, #156: the file set no language, and French was spell-checked as English).
        var tag = WordLanguageTag(document.Language);
        var lang = new Languages { Val = "en-US" };
        switch (tag[..2])
        {
            case "zh" or "ja" or "ko": lang.EastAsia = tag; break;
            case "ar" or "he" or "fa": lang.Bidi = tag; break;
            default: lang.Val = tag; break;
        }
        styles.Append(new DocDefaults(new RunPropertiesDefault(new RunPropertiesBaseStyle(lang))));

        // Normal, Title, Quote and TOC Heading (MCP-105): every style here is BasedOn Normal, which
        // wasn't defined, so Word fell back to its own defaults; the document's font size goes here.
        var normal = new Style { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true };
        normal.Append(new StyleName { Val = "Normal" });
        normal.Append(new PrimaryStyle());
        normal.Append(new StyleParagraphProperties(new SpacingBetweenLines { After = "120", Line = "264", LineRule = LineSpacingRuleValues.Auto }));
        normal.Append(new StyleRunProperties(new FontSize { Val = (Math.Clamp(document.FontSize, 8, 20) * 2).ToString() }));
        styles.Append(normal);

        var title = new Style { Type = StyleValues.Paragraph, StyleId = "Title" };
        title.Append(new StyleName { Val = "Title" });
        title.Append(new BasedOn { Val = "Normal" });
        title.Append(new NextParagraphStyle { Val = "Normal" });
        title.Append(new PrimaryStyle());
        title.Append(new StyleParagraphProperties(new Justification { Val = JustificationValues.Center }, new SpacingBetweenLines { After = "120" }));
        title.Append(new StyleRunProperties(new Bold(), new FontSize { Val = "40" }));
        styles.Append(title);

        var quote = new Style { Type = StyleValues.Paragraph, StyleId = "Quote" };
        quote.Append(new StyleName { Val = "Quote" });
        quote.Append(new BasedOn { Val = "Normal" });
        quote.Append(new NextParagraphStyle { Val = "Normal" });
        quote.Append(new PrimaryStyle());
        quote.Append(new StyleRunProperties(new Italic()));
        styles.Append(quote);

        // The contents' own heading: looks like a heading, but outside the outline, so the table of
        // contents doesn't list itself (it was Heading1).
        var tocHeading = new Style { Type = StyleValues.Paragraph, StyleId = "TOCHeading" };
        tocHeading.Append(new StyleName { Val = "TOC Heading" });
        tocHeading.Append(new BasedOn { Val = "Normal" });
        tocHeading.Append(new NextParagraphStyle { Val = "Normal" });
        tocHeading.Append(new StyleParagraphProperties(new SpacingBetweenLines { Before = "240", After = "120" }));
        tocHeading.Append(new StyleRunProperties(new Bold(), new FontSize { Val = GetHeadingFontSize(1) }));
        styles.Append(tocHeading);

        // Add heading styles
        for (int level = 1; level <= 6; level++)
        {
            var headingStyle = new Style
            {
                Type = StyleValues.Paragraph,
                StyleId = $"Heading{level}",
                CustomStyle = false
            };
            headingStyle.Append(new StyleName { Val = $"heading {level}" });
            headingStyle.Append(new BasedOn { Val = "Normal" });
            headingStyle.Append(new NextParagraphStyle { Val = "Normal" });

            var pPr = new StyleParagraphProperties();
            pPr.Append(new OutlineLevel { Val = level - 1 });
            pPr.Append(new SpacingBetweenLines { Before = "240", After = "120" });
            headingStyle.Append(pPr);

            var rPr = new StyleRunProperties();
            rPr.Append(new Bold());
            rPr.Append(new FontSize { Val = GetHeadingFontSize(level) });
            headingStyle.Append(rPr);

            styles.Append(headingStyle);
        }

        // Word's built-in Caption style, so captions look like captions and
        // Word's "Insert Caption" / cross-reference tools recognise them.
        var captionStyle = new Style { Type = StyleValues.Paragraph, StyleId = "Caption" };
        captionStyle.Append(new StyleName { Val = "caption" });
        captionStyle.Append(new BasedOn { Val = "Normal" });
        captionStyle.Append(new StyleParagraphProperties(new SpacingBetweenLines { Before = "120", After = "120" }));
        captionStyle.Append(new StyleRunProperties(new Italic(), new FontSize { Val = "20" }));
        styles.Append(captionStyle);

        // Add code style
        var codeStyle = new Style
        {
            Type = StyleValues.Paragraph,
            StyleId = "Code",
            CustomStyle = true
        };
        codeStyle.Append(new StyleName { Val = "Code" });
        // w:pPr before w:rPr (schema order).
        var codePPr = new StyleParagraphProperties();
        codePPr.Append(new Shading { Val = ShadingPatternValues.Clear, Fill = "F0F0F0" });
        codeStyle.Append(codePPr);
        var codeRPr = new StyleRunProperties();
        codeRPr.Append(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" });
        codeRPr.Append(new FontSize { Val = "20" }); // 10pt
        codeStyle.Append(codeRPr);
        styles.Append(codeStyle);

        stylesPart.Styles = styles;
        stylesPart.Styles.Save();
    }

    /// <summary>Word's tag for a Lilia language code (DocumentLanguage's codes), en-US when unknown (launch-bot #156).</summary>
    internal static string WordLanguageTag(string? code) => (code ?? "").Trim().ToLowerInvariant() switch
    {
        "en-gb" => "en-GB",
        "fr" => "fr-FR", "de" => "de-DE", "es" => "es-ES", "it" => "it-IT", "pt" => "pt-PT", "nl" => "nl-NL",
        "pl" => "pl-PL", "sv" => "sv-SE", "tr" => "tr-TR", "ru" => "ru-RU", "el" => "el-GR",
        "ar" => "ar-SA", "fa" => "fa-IR", "he" => "he-IL", "zh" => "zh-CN", "ja" => "ja-JP", "ko" => "ko-KR",
        _ => "en-US",
    };

    private string GetHeadingFontSize(int level)
    {
        return level switch
        {
            1 => "48", // 24pt
            2 => "36", // 18pt
            3 => "28", // 14pt
            4 => "24", // 12pt
            5 => "22", // 11pt
            _ => "22"  // 11pt
        };
    }

    private void AddNumberingDefinitions(MainDocumentPart mainPart)
    {
        var numberingPart = mainPart.AddNewPart<NumberingDefinitionsPart>();
        var numbering = new Numbering();

        // Nine levels each, as Word addresses them: a nested list used to fall back to level 0's
        // bullet or number (MCP-99). Numbered levels follow LaTeX's enumerate: 1. (a) i. A.
        var bulletAbstract = new AbstractNum { AbstractNumberId = 0 };
        string[] bullets = ["•", "◦", "▪"];
        for (var lvl = 0; lvl < 9; lvl++)
        {
            var level = new Level { LevelIndex = lvl };
            level.Append(new NumberingFormat { Val = NumberFormatValues.Bullet });
            level.Append(new LevelText { Val = bullets[lvl % bullets.Length] });
            level.Append(new LevelJustification { Val = LevelJustificationValues.Left });
            level.Append(new PreviousParagraphProperties(new Indentation { Left = (720 * (lvl + 1)).ToString(), Hanging = "360" }));
            bulletAbstract.Append(level);
        }
        numbering.Append(bulletAbstract);

        var numberedAbstract = new AbstractNum { AbstractNumberId = 1 };
        (NumberFormatValues Format, string Text)[] numbers =
        [
            (NumberFormatValues.Decimal, "%1."), (NumberFormatValues.LowerLetter, "(%2)"),
            (NumberFormatValues.LowerRoman, "%3."), (NumberFormatValues.UpperLetter, "%4."),
        ];
        for (var lvl = 0; lvl < 9; lvl++)
        {
            var (format, pattern) = numbers[lvl % numbers.Length];
            var level = new Level { LevelIndex = lvl };
            level.Append(new StartNumberingValue { Val = 1 });
            level.Append(new NumberingFormat { Val = format });
            level.Append(new LevelText { Val = pattern.Replace("%" + (lvl % numbers.Length + 1), "%" + (lvl + 1)) });
            level.Append(new LevelJustification { Val = LevelJustificationValues.Left });
            level.Append(new PreviousParagraphProperties(new Indentation { Left = (720 * (lvl + 1)).ToString(), Hanging = "360" }));
            numberedAbstract.Append(level);
        }
        numbering.Append(numberedAbstract);

        // Numbering instances
        numbering.Append(new NumberingInstance { NumberID = 1, AbstractNumId = new AbstractNumId { Val = 0 } });
        numbering.Append(new NumberingInstance { NumberID = 2, AbstractNumId = new AbstractNumId { Val = 1 } });

        numberingPart.Numbering = numbering;
        numberingPart.Numbering.Save();
    }

    private Task<IEnumerable<OpenXmlElement>> ConvertBlock(
        ExportBlock block, MainDocumentPart mainPart, ExportOptions options, ExportDocument document)
    {
        return block.Type.ToLowerInvariant() switch
        {
            "equation" => ConvertEquation(block, mainPart),
            _ => Task.FromResult(ConvertBlockSync(block, mainPart, options, document))
        };
    }

    private IEnumerable<OpenXmlElement> ConvertBlockSync(
        ExportBlock block, MainDocumentPart mainPart, ExportOptions options, ExportDocument document)
    {
        return block.Type.ToLowerInvariant() switch
        {
            "paragraph" => ConvertParagraph(block),
            "heading" => ConvertHeading(block),
            "code" => ConvertCode(block),
            "list" => ConvertList(block, mainPart),
            "table" => ConvertTable(block, document.Names),
            "figure" => ConvertFigure(block, mainPart, document.Names),
            "blockquote" => ConvertBlockquote(block),
            "theorem" => ConvertTheorem(block),
            "title" => ConvertTitle(block),
            "matter" => ConvertMatter(block),
            "abstract" => ConvertAbstract(block, document.Names),
            "bibliography" => ConvertBibliography(options, document),
            "pagebreak" => ConvertPageBreak(),
            "tableofcontents" => ConvertTableOfContents(block, document.Names),
            "algorithm" => ConvertAlgorithm(block),
            "callout" => ConvertCallout(block),
            "footnote" => ConvertFootnote(block, mainPart),
            _ => ConvertUnknownBlock(block),
        };
    }

    /// <summary>
    /// Default-case fallback in the export switch — emit telemetry so
    /// the dev team sees the silent fallback, then emit the content as
    /// a paragraph (graceful degradation, doesn't lose user content).
    /// Tier 3 of the export defence-in-depth strategy.
    /// </summary>
    private IEnumerable<OpenXmlElement> ConvertUnknownBlock(ExportBlock block)
    {
        _telemetry.Record(new ImportTelemetryRecord
        {
            EventKind = "silent_fallback",
            Severity = "warn",
            SourceFormat = "docx",
            TokenOrEnv = block.Type,
            BlockKindEmitted = "paragraph",
            SampleText = $"block.type={block.Type}",
        });
        return ConvertParagraph(block);
    }

    private IEnumerable<OpenXmlElement> ConvertParagraph(ExportBlock block)
    {
        var para = new Paragraph();
        var content = block.Content;
        JustificationValues? justify = content.Alignment switch
        {
            "center" => JustificationValues.Center,
            "right" => JustificationValues.Right,
            "justify" => JustificationValues.Both,
            _ => null,
        };
        if (justify is { } j) para.AppendChild(new ParagraphProperties(new Justification { Val = j }));

        if (content.RichText != null && content.RichText.Count > 0)
        {
            foreach (var span in content.RichText)
            {
                para.AppendChild(CreateSpanElement(span));
            }
        }
        else if (!string.IsNullOrEmpty(content.Text))
        {
            var run = new Run(new Text(content.Text) { Space = SpaceProcessingModeValues.Preserve });
            para.AppendChild(run);
        }

        return [para];
    }

    private IEnumerable<OpenXmlElement> ConvertHeading(ExportBlock block)
    {
        var content = block.Content;
        var level = content.Level ?? 1;
        level = Math.Max(1, Math.Min(6, level));

        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new ParagraphStyleId { Val = $"Heading{level}" });
        para.Append(pPr);

        if (!string.IsNullOrEmpty(content.Text))
        {
            var run = new Run(new Text(content.Text) { Space = SpaceProcessingModeValues.Preserve });
            para.AppendChild(run);
        }

        return [para];
    }

    private const string MathNs = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <summary>
    /// First value that is neither null nor empty, or "". Plain `??` would stop
    /// at an empty string, so a half-migrated block carrying `source: ""`
    /// alongside a real `latex` would export as a blank equation.
    /// </summary>
    private static string Coalesce(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";

    /// <summary>
    /// A display equation's paragraph: centred, and its number "(n)" at the right margin when it has
    /// one (a centre and a right tab stop).
    /// </summary>
    private static Paragraph EquationParagraph(string omml, string? number)
    {
        var para = new Paragraph();
        if (!string.IsNullOrEmpty(number))
        {
            para.InnerXml = $"<w:pPr xmlns:w=\"{WordNs}\"><w:tabs><w:tab w:val=\"center\" w:pos=\"4513\"/><w:tab w:val=\"right\" w:pos=\"9026\"/></w:tabs></w:pPr>"
                + $"<w:r xmlns:w=\"{WordNs}\"><w:tab/></w:r>" + omml
                + $"<w:r xmlns:w=\"{WordNs}\"><w:tab/><w:t>({System.Security.SecurityElement.Escape(number)})</w:t></w:r>";
        }
        else
        {
            var pPrXml = $"<w:pPr xmlns:w=\"{WordNs}\"><w:jc w:val=\"center\"/></w:pPr>";
            para.InnerXml = pPrXml + $"<m:oMathPara xmlns:m=\"{MathNs}\">{omml}</m:oMathPara>";
        }
        return para;
    }

    private async Task<IEnumerable<OpenXmlElement>> ConvertEquation(ExportBlock block, MainDocumentPart mainPart)
    {
        var content = block.Content;
        // `source` is the current name, `latex` the legacy one; both are read so
        // documents stored either side of the rename export identically. Mirrors
        // Lilia.Core.Blocks.EquationContent, which does the same for the JSON
        // renderers — this path deserialises into a typed DTO instead.
        var latex = Coalesce(content.Source, content.Latex, content.Text);
        var displayMode = content.DisplayMode ?? true;

        // A numbered align or gather: a paragraph per row, each with its own number, as the PDF
        // numbers them (8 Nov 2026). The rows are no longer aligned with each other on "=".
        if (displayMode && content.EquationRows is { Count: > 1 } rows && _latexToOmmlConverter != null)
        {
            var paragraphs = new List<OpenXmlElement>();
            foreach (var row in rows)
            {
                var (rowOmml, ok, _) = _latexToOmmlConverter.Convert(row.Latex);
                if (!ok || string.IsNullOrEmpty(rowOmml)) { paragraphs.Clear(); break; }
                try { paragraphs.Add(EquationParagraph(rowOmml, row.Number)); }
                catch { paragraphs.Clear(); break; }   // the whole block, as one paragraph, below
            }
            if (paragraphs.Count > 0) return paragraphs;
        }

        // Path 1: OMML (native Word math — editable, accessible)
        if (_latexToOmmlConverter != null && !string.IsNullOrWhiteSpace(latex))
        {
            var (omml, success, _) = _latexToOmmlConverter.Convert(latex);
            if (success && !string.IsNullOrEmpty(omml))
            {
                try
                {
                    if (displayMode) return [EquationParagraph(omml, content.EquationNumber)];
                    var para = new Paragraph();
                    para.InnerXml = omml;
                    return [para];
                }
                catch { /* fall through */ }
            }
        }

        // Path 2: PNG image via pdflatex (for complex expressions OMML can't handle)
        if (_equationImageRenderer != null && !string.IsNullOrWhiteSpace(latex))
        {
            try
            {
                var png = await _equationImageRenderer.RenderToPngAsync(latex, displayMode);
                if (png != null && png.Length > 0)
                {
                    var imgPara = EmbedEquationPng(png, mainPart, displayMode, latex);
                    if (imgPara != null) return [imgPara];
                }
            }
            catch { /* fall through */ }
        }

        // Path 3: plain italic text (last resort — at least the LaTeX is readable)
        var fallback = new Paragraph();
        if (displayMode)
        {
            var pPr = new ParagraphProperties();
            pPr.Append(new Justification { Val = JustificationValues.Center });
            fallback.Append(pPr);
        }
        var run = new Run();
        var rPr = new RunProperties();
        rPr.Append(new Italic());
        run.Append(rPr);
        run.Append(new Text(displayMode ? $"[{latex}]" : $"${latex}$") { Space = SpaceProcessingModeValues.Preserve });
        fallback.AppendChild(run);
        return [fallback];
    }

    private Paragraph? EmbedEquationPng(byte[] png, MainDocumentPart mainPart, bool displayMode, string altText)
    {
        var imagePart = mainPart.AddImagePart(ImagePartType.Png);
        using (var stream = new MemoryStream(png))
            imagePart.FeedData(stream);

        var relationshipId = mainPart.GetIdOfPart(imagePart);

        // Estimate size: 150 DPI, scale to fit within 4 inches wide
        var widthEmu  = Math.Min((long)(4 * 914400), (long)(png.Length / 10 * 914400 / 150));
        var heightEmu = widthEmu / 3; // rough 3:1 aspect for inline math

        var drawing = CreateImageDrawing(relationshipId, Math.Max(widthEmu, 457200), Math.Max(heightEmu, 152400), altText);
        var para = new Paragraph(new Run(drawing));
        if (displayMode)
        {
            var pPr = new ParagraphProperties();
            pPr.Append(new Justification { Val = JustificationValues.Center });
            para.PrependChild(pPr);
        }
        return para;
    }

    private IEnumerable<OpenXmlElement> ConvertCode(ExportBlock block)
    {
        var content = block.Content;
        var code = content.Code ?? content.Text ?? "";
        var lines = code.Split('\n');
        var elements = new List<OpenXmlElement>();
        // "Listing 2: …" above the code, as the LaTeX export prints it; the .docx had no caption.
        if (string.Equals(block.Type, "code", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(content.Caption))
            elements.Add(CaptionParagraph("Listing", content.CaptionNumber, content.Caption!, center: false, content.CaptionRichText, content.CaptionChapter));

        foreach (var line in lines)
        {
            var para = new Paragraph();
            var pPr = new ParagraphProperties();
            pPr.Append(new ParagraphStyleId { Val = "Code" });
            para.Append(pPr);

            var run = new Run();
            var runProps = new RunProperties();
            runProps.Append(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" });
            run.Append(runProps);
            run.Append(new Text(line) { Space = SpaceProcessingModeValues.Preserve });
            para.AppendChild(run);

            elements.Add(para);
        }

        return elements;
    }

    private IEnumerable<OpenXmlElement> ConvertList(ExportBlock block, MainDocumentPart mainPart)
    {
        var elements = new List<OpenXmlElement>();
        var content = block.Content;
        var isOrdered = content.ListType?.ToLowerInvariant() == "ordered";
        var numId = isOrdered ? NewNumberedList(mainPart, content.LabelFormat, content.Start) : 1;

        // A description list: each term in bold, then its description, the following lines indented
        // (as LaTeX's description environment prints it). Its descriptions were dropped (MCP-95).
        if (content.ListType?.ToLowerInvariant() == "description" && content.Items != null)
        {
            AppendDescriptionItems(content.Items, 0, elements);
            return elements;
        }

        // Walks Children too. It used to iterate Items only, so a nested list
        // exported its top level and silently dropped everything under it --
        // the sub-points of an argument, gone, with no error anywhere.
        if (content.Items != null)
        {
            AppendListItems(content.Items, numId, isOrdered, 0, elements, mainPart);
        }

        return elements;
    }

    /// <summary>
    /// One list item and everything nested beneath it.
    ///
    /// <para><paramref name="depth"/> is the fallback indent level, used when an
    /// item does not carry its own: a child of a level-0 item sits at level 1
    /// whether or not anyone said so. Word's numbering definition addresses
    /// nine levels, so deeper nesting is clamped rather than dropped.</para>
    ///
    /// <para>A sub-list of the other kind (a bullet list under a numbered point,
    /// API #483) gets its own numbering: the bullets, or a new numbered list.</para>
    /// </summary>
    private void AppendListItems(
        List<ExportListItem> items, int numId, bool ordered, int depth, List<OpenXmlElement> into, MainDocumentPart mainPart)
    {
        foreach (var item in items)
        {
            var level = Math.Clamp(item.Level > 0 ? item.Level : depth, 0, 8);

            var para = new Paragraph();
            var pPr = new ParagraphProperties();
            var numPr = new NumberingProperties();
            numPr.Append(new NumberingLevelReference { Val = level });
            numPr.Append(new NumberingId { Val = numId });
            pPr.Append(numPr);
            para.Append(pPr);

            if (item.RichText is { Count: > 0 })
            {
                foreach (var span in item.RichText) para.AppendChild(CreateSpanElement(span));
            }
            else
            {
                para.AppendChild(new Run(
                    new Text(item.Text) { Space = SpaceProcessingModeValues.Preserve }));
            }

            into.Add(para);

            if (item.Children is { Count: > 0 })
            {
                if (item.ChildrenOrdered is { } childOrdered && childOrdered != ordered)
                    AppendListItems(item.Children, childOrdered ? NewNumberedList(mainPart) : 1, childOrdered, level + 1, into, mainPart);
                else
                    AppendListItems(item.Children, numId, ordered, level + 1, into, mainPart);
            }
        }
    }

    /// <summary>
    /// Each numbered list counts from 1, as each LaTeX enumerate does: they all shared one Word
    /// numbering, so a second list went on from the first.
    /// </summary>
    private static int NewNumberedList(MainDocumentPart mainPart, string? labelFormat = null, int? start = null)
    {
        var numbering = mainPart.NumberingDefinitionsPart?.Numbering;
        if (numbering is null) return 2;
        var id = numbering.Elements<NumberingInstance>().Max(n => (int)(n.NumberID?.Value ?? 0)) + 1;
        var instance = new NumberingInstance { NumberID = id, AbstractNumId = new AbstractNumId { Val = 1 } };
        for (var lvl = 0; lvl < 9; lvl++)
        {
            var levelOverride = new LevelOverride(new StartOverrideNumberingValue { Val = lvl == 0 ? start ?? 1 : 1 }) { LevelIndex = lvl };
            // The list's own label style on its first level, as the LaTeX export writes it (\begin{enumerate}
            // [label=(\Roman*), start=3]): Word showed every numbered list as "1. 2." (MCP-117).
            if (lvl == 0 && LabelStyle(labelFormat) is { } style)
            {
                var shared = numbering.Elements<AbstractNum>().FirstOrDefault(a => a.AbstractNumberId?.Value == 1)?
                    .Elements<Level>().FirstOrDefault(l => l.LevelIndex?.Value == 0);
                var level = (Level?)shared?.CloneNode(true) ?? new Level { LevelIndex = 0 };
                level.RemoveAllChildren<StartNumberingValue>();
                level.RemoveAllChildren<NumberingFormat>();
                level.RemoveAllChildren<LevelText>();
                level.PrependChild(new LevelText { Val = style.Text });
                level.PrependChild(new NumberingFormat { Val = style.Format });
                level.PrependChild(new StartNumberingValue { Val = start ?? 1 });
                levelOverride.Append(level);
            }
            instance.Append(levelOverride);
        }
        numbering.Append(instance);
        return id;
    }

    /// <summary>Word's format and label for a list's labelFormat; null for the default numbers.</summary>
    private static (NumberFormatValues Format, string Text)? LabelStyle(string? labelFormat) => labelFormat switch
    {
        "alpha" => (NumberFormatValues.LowerLetter, "(%1)"),
        "Alpha" => (NumberFormatValues.UpperLetter, "(%1)"),
        "roman" => (NumberFormatValues.LowerRoman, "(%1)"),
        "Roman" => (NumberFormatValues.UpperRoman, "(%1)"),
        _ => null,
    };

    private void AppendDescriptionItems(List<ExportListItem> items, int depth, List<OpenXmlElement> into)
    {
        foreach (var item in items)
        {
            var indent = 360 * (depth + 1);
            var para = new Paragraph(new ParagraphProperties(
                new Indentation { Left = indent.ToString(), Hanging = "360" }));
            var term = item.RichText is { Count: > 0 } ? item.RichText : [new ExportRichTextSpan { Text = item.Text }];
            foreach (var span in term)
            {
                if (string.IsNullOrEmpty(span.Equation)) span.Bold = true;
                para.AppendChild(CreateSpanElement(span));
            }
            if (item.Description is { Count: > 0 } description)
            {
                para.AppendChild(new Run(new Text(" ") { Space = SpaceProcessingModeValues.Preserve }));
                foreach (var span in description) para.AppendChild(CreateSpanElement(span));
            }
            into.Add(para);
            if (item.Children is { Count: > 0 }) AppendDescriptionItems(item.Children, depth + 1, into);
        }
    }

    /// <summary>
    /// Word's fixed highlight palette. An unrecognised colour returns null and
    /// the run is emitted unhighlighted -- losing a highlight is a cosmetic
    /// loss, and it beats losing the document.
    /// </summary>
    private static HighlightColorValues? ParseHighlight(string name) =>
        name.Trim().ToLowerInvariant() switch
        {
            "yellow" => HighlightColorValues.Yellow,
            "green" => HighlightColorValues.Green,
            "cyan" => HighlightColorValues.Cyan,
            "magenta" => HighlightColorValues.Magenta,
            "blue" => HighlightColorValues.Blue,
            "red" => HighlightColorValues.Red,
            "darkblue" => HighlightColorValues.DarkBlue,
            "darkcyan" => HighlightColorValues.DarkCyan,
            "darkgreen" => HighlightColorValues.DarkGreen,
            "darkmagenta" => HighlightColorValues.DarkMagenta,
            "darkred" => HighlightColorValues.DarkRed,
            "darkyellow" => HighlightColorValues.DarkYellow,
            "darkgray" or "darkgrey" => HighlightColorValues.DarkGray,
            "lightgray" or "lightgrey" => HighlightColorValues.LightGray,
            "black" => HighlightColorValues.Black,
            "white" => HighlightColorValues.White,
            "none" => HighlightColorValues.None,
            _ => null,
        };

    /// <summary>
    /// Number captioned tables and figures in document order, as LaTeX's
    /// counters do — only a block with a caption takes a number.
    /// </summary>
    private static void NumberCaptions(IEnumerable<ExportBlock> blocks)
    {
        int tables = 0, figures = 0, listings = 0, algorithms = 0;
        string? chapter = null;
        foreach (var b in blocks)
        {
            if (b.Content is null || string.IsNullOrWhiteSpace(b.Content.Caption)) continue;
            // In a chapter class (the export stamps CaptionChapter) each chapter restarts tables, figures and
            // listings, "Table 2.1", as LaTeX does (MCP-96); algorithms run on.
            if (b.Content.CaptionChapter is { } c && c != chapter) { chapter = c; tables = figures = listings = 0; }
            if (string.Equals(b.Type, "table", StringComparison.OrdinalIgnoreCase)) b.Content.CaptionNumber = ++tables;
            else if (string.Equals(b.Type, "figure", StringComparison.OrdinalIgnoreCase)) b.Content.CaptionNumber = ++figures;
            // Listing and algorithm captions, numbered as LaTeX numbers them (MCP-105: they were gone).
            else if (string.Equals(b.Type, "code", StringComparison.OrdinalIgnoreCase)) b.Content.CaptionNumber = ++listings;
            else if (string.Equals(b.Type, "algorithm", StringComparison.OrdinalIgnoreCase)) b.Content.CaptionNumber = ++algorithms;
        }
    }

    /// <summary>
    /// A Word caption: the built-in Caption style, "Table " + a SEQ field + ": "
    /// + the text. The field is what Word numbers (and cross-references point
    /// at — Olivia, 23 Sep: use Word's own fields, so Word numbers them); the
    /// run inside it is the number shown before Word updates fields.
    /// </summary>
    // names: the label and separator shown in the document's language ("Tableau 1 – "); the field keeps the
    // English identifier (SEQ Table), so Word's numbering and cross-references are unchanged (17 Nov 2026,
    // launch-bot #156).
    private Paragraph CaptionParagraph(string label, int? number, string text, bool center, List<ExportRichTextSpan>? runs = null, string? chapter = null, ExportNames? names = null)
    {
        var shown = names is null ? label : label switch { "Table" => names.Table, "Figure" => names.Figure, _ => label };
        var separator = names?.CaptionSeparator ?? ": ";
        var para = new Paragraph();
        var pPr = new ParagraphProperties(new ParagraphStyleId { Val = "Caption" });
        if (center) pPr.Append(new Justification { Val = JustificationValues.Center });
        para.Append(pPr);
        if (number is int n)
        {
            para.Append(new Run(new Text($"{shown} " + (chapter is { } c ? $"{c}." : "")) { Space = SpaceProcessingModeValues.Preserve }));
            // Within a chapter the field restarts at each Heading 1 (\\s 1), as the number does.
            para.Append(new SimpleField(new Run(new Text(n.ToString()))) { Instruction = chapter is null ? $" SEQ {label} \\* ARABIC " : $" SEQ {label} \\* ARABIC \\s 1 " });
            para.Append(new Run(new Text(separator) { Space = SpaceProcessingModeValues.Preserve }));
        }
        if (runs is { Count: > 0 })
            foreach (var span in runs) para.AppendChild(CreateSpanElement(span));
        else
            para.Append(new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
        return para;
    }

    private IEnumerable<OpenXmlElement> ConvertTable(ExportBlock block, ExportNames? names = null)
    {
        // The caption goes above the table, as the LaTeX export places it.
        if (!string.IsNullOrWhiteSpace(block.Content?.Caption))
            yield return CaptionParagraph("Table", block.Content.CaptionNumber, block.Content.Caption!, center: true, block.Content.CaptionRichText, block.Content.CaptionChapter, names);
        foreach (var element in ConvertTableBody(block)) yield return element;
    }

    private IEnumerable<OpenXmlElement> ConvertTableBody(ExportBlock block)
    {
        var table = new Table();
        var content = block.Content;

        // Table properties
        var tblPr = new TableProperties();
        tblPr.Append(new TableBorders(
            new TopBorder { Val = BorderValues.Single, Size = 4 },
            new BottomBorder { Val = BorderValues.Single, Size = 4 },
            new LeftBorder { Val = BorderValues.Single, Size = 4 },
            new RightBorder { Val = BorderValues.Single, Size = 4 },
            new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
            new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 }
        ));
        tblPr.Append(new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct });
        table.Append(tblPr);
        // The grid the spans count against (w:tblGrid is required, and gridSpan needs it).
        var gridColumns = content.Rows is { Count: > 0 } ? content.Rows.Max(r => r.Sum(c => Math.Max(1, c.ColSpan))) : 0;
        if (gridColumns > 0)
            table.Append(new TableGrid(Enumerable.Range(0, gridColumns).Select(_ => new GridColumn { Width = (9000 / gridColumns).ToString() })));

        if (content.Rows != null)
        {
            // Header rows: the column headings, and the group headers above them (MCP-93).
            var headerRows = content.HeaderRows ?? ((content.HasHeader ?? false) ? 1 : 0);
            var rowIndex = 0;
            foreach (var rowData in content.Rows)
            {
                var row = new TableRow();
                var isFirstRow = rowIndex++ < headerRows;

                // Header rows repeat on every page.
                if (isFirstRow)
                {
                    var trPr = new TableRowProperties();
                    trPr.Append(new TableHeader());
                    row.Append(trPr);
                }

                foreach (var cellData in rowData)
                {
                    var cell = new TableCell();

                    // Cell properties
                    var tcPr = new TableCellProperties();
                    if (cellData.ColSpan > 1)
                    {
                        tcPr.Append(new GridSpan { Val = cellData.ColSpan });
                    }
                    // A cell spanning rows starts a vertical merge; the places under it continue it.
                    if (cellData.RowSpan > 1)
                        tcPr.Append(new VerticalMerge { Val = MergedCellValues.Restart });
                    else if (cellData.MergedAbove)
                        tcPr.Append(new VerticalMerge());
                    cell.Append(tcPr);
                    if (cellData.MergedAbove)
                    {
                        cell.Append(new Paragraph());
                        row.Append(cell);
                        continue;
                    }

                    // Cell content, aligned as its column (launch-bot #199).
                    var para = new Paragraph();
                    if (cellData.Align is { } cellAlign)
                        para.Append(new ParagraphProperties(new Justification
                        { Val = cellAlign == "center" ? JustificationValues.Center : JustificationValues.Right }));
                    if (isFirstRow && cellData.RichText is { Count: > 0 })
                    {
                        // Bold, with its maths as equations.
                        foreach (var span in cellData.RichText)
                        {
                            if (string.IsNullOrEmpty(span.Equation)) span.Bold = true;
                            para.AppendChild(CreateSpanElement(span));
                        }
                    }
                    else if (isFirstRow)
                    {
                        var run = new Run();
                        run.Append(new RunProperties(new Bold()));
                        run.Append(new Text(cellData.Text) { Space = SpaceProcessingModeValues.Preserve });
                        para.Append(run);
                    }
                    else if (cellData.RichText is { Count: > 0 })
                    {
                        // The cell's runs: bold, italic, its maths as Word equations. Only the plain
                        // text was written, so \textbf{…} and $…$ showed as typed (13 Oct sweep).
                        foreach (var span in cellData.RichText) para.AppendChild(CreateSpanElement(span));
                    }
                    else
                    {
                        para.Append(new Run(new Text(cellData.Text) { Space = SpaceProcessingModeValues.Preserve }));
                    }
                    cell.Append(para);

                    row.Append(cell);
                }

                table.Append(row);
            }
        }

        if (content.TableNotes is not { Count: > 0 } notes) return [table];

        // The table's notes under it, each after its mark, as threeparttable prints them.
        var elements = new List<OpenXmlElement> { table };
        foreach (var (mark, text) in notes)
        {
            var note = new Paragraph(new ParagraphProperties(new SpacingBetweenLines { Before = "0", After = "0" }));
            note.Append(new Run(new RunProperties(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript }, new FontSize { Val = "18" }),
                new Text(mark) { Space = SpaceProcessingModeValues.Preserve }));
            note.Append(new Run(new RunProperties(new FontSize { Val = "18" }), new Text(" " + text) { Space = SpaceProcessingModeValues.Preserve }));
            elements.Add(note);
        }
        return elements;
    }

    private IEnumerable<OpenXmlElement> ConvertFigure(ExportBlock block, MainDocumentPart mainPart, ExportNames? names = null)
    {
        var elements = new List<OpenXmlElement>();
        var content = block.Content;

        // If there's image data, add the image
        if (content.Image != null && !string.IsNullOrEmpty(content.Image.Data))
        {
            try
            {
                var imageBytes = Convert.FromBase64String(content.Image.Data);
                var imagePartType = content.Image.MimeType?.ToLowerInvariant() switch
                {
                    "image/png" => ImagePartType.Png,
                    "image/gif" => ImagePartType.Gif,
                    "image/bmp" => ImagePartType.Bmp,
                    "image/tiff" => ImagePartType.Tiff,
                    _ => ImagePartType.Jpeg
                };
                var imagePart = mainPart.AddImagePart(imagePartType);
                using (var stream = new MemoryStream(imageBytes))
                {
                    imagePart.FeedData(stream);
                }

                var relationshipId = mainPart.GetIdOfPart(imagePart);
                var widthEmu = (long)((content.Image.Width ?? 400) * 914400 / 96);
                var heightEmu = (long)((content.Image.Height ?? 300) * 914400 / 96);

                var drawing = CreateImageDrawing(relationshipId, widthEmu, heightEmu, content.Image.AltText ?? "Image");
                var para = new Paragraph(new Run(drawing));

                // Center the image
                var pPr = new ParagraphProperties();
                pPr.Append(new Justification { Val = JustificationValues.Center });
                para.PrependChild(pPr);

                elements.Add(para);
            }
            catch
            {
                // If image fails, add placeholder text
                var para = new Paragraph(new Run(new Text("[Image]")));
                elements.Add(para);
            }
        }
        else
        {
            // No image to place (a drawing that did not render, a link Lilia cannot read): a framed
            // placeholder, so the figure isn't a caption floating alone (MCP-104).
            var alt = content.Image?.AltText;
            elements.Add(new Paragraph(
                new ParagraphProperties(
                    new ParagraphBorders(
                        new TopBorder { Val = BorderValues.Single, Size = 4, Color = "999999" },
                        new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "999999" },
                        new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "999999" },
                        new RightBorder { Val = BorderValues.Single, Size = 4, Color = "999999" }),
                    new SpacingBetweenLines { Before = "240", After = "240" },
                    new Justification { Val = JustificationValues.Center }),
                new Run(new RunProperties(new Italic(), new Color { Val = "666666" }),
                    new Text(string.IsNullOrWhiteSpace(alt) ? "[Figure: see the PDF export]" : $"[Figure: {alt}]") { Space = SpaceProcessingModeValues.Preserve })));
        }

        // Add caption if present — "Figure N: …", as the PDF prints it.
        if (!string.IsNullOrEmpty(content.Caption))
            elements.Add(CaptionParagraph("Figure", content.CaptionNumber, content.Caption, center: true, content.CaptionRichText, content.CaptionChapter, names));

        if (elements.Count == 0)
        {
            elements.Add(new Paragraph(new Run(new Text("[Figure]"))));
        }

        return elements;
    }

    private Drawing CreateImageDrawing(string relationshipId, long widthEmu, long heightEmu, string altText)
    {
        var element = new Drawing(
            new DW.Inline(
                new DW.Extent { Cx = widthEmu, Cy = heightEmu },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = 1U, Name = altText, Description = altText },
                new DW.NonVisualGraphicFrameDrawingProperties(
                    new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(
                    new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = 0U, Name = altText },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = relationshipId },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0L, Y = 0L },
                                    new A.Extents { Cx = widthEmu, Cy = heightEmu }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }))
                    ) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })
            ) { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U });

        return element;
    }

    private IEnumerable<OpenXmlElement> ConvertBlockquote(ExportBlock block)
    {
        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new ParagraphStyleId { Val = "Quote" });
        pPr.Append(new ParagraphBorders(
            new LeftBorder { Val = BorderValues.Single, Size = 24, Color = "CCCCCC" }
        ));
        pPr.Append(new Indentation { Left = "720" });
        para.Append(pPr);

        // Its runs, italic, each line break a Word line break: a verse is its lines, and a newline
        // inside w:t showed as one run-on line (MCP-97).
        var spans = block.Content.RichText is { Count: > 0 } rich
            ? rich
            : [new ExportRichTextSpan { Text = block.Content.Text ?? "" }];
        foreach (var span in spans)
        {
            if (!string.IsNullOrEmpty(span.Equation) || !span.Text.Contains('\n'))
            {
                if (string.IsNullOrEmpty(span.Equation)) span.Italic = true;
                para.AppendChild(CreateSpanElement(span));
                continue;
            }
            var lines = span.Text.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) para.AppendChild(new Run(new Break()));
                if (lines[i].Length == 0) continue;
                para.AppendChild(new Run(new RunProperties(new Italic()), new Text(lines[i]) { Space = SpaceProcessingModeValues.Preserve }));
            }
        }

        if (string.IsNullOrWhiteSpace(block.Content.Attribution)) return [para];
        var attribution = new Paragraph(
            new ParagraphProperties(new Justification { Val = JustificationValues.Right }),
            new Run(new Text("— " + block.Content.Attribution) { Space = SpaceProcessingModeValues.Preserve }));
        return [para, attribution];
    }

    /// <summary>
    /// A real Word footnote: its text in the footnotes part, its mark at the end of the paragraph
    /// (or table cell) before it. A footnote with nothing before it gets a paragraph for its mark.
    /// </summary>
    private void AppendFootnote(ExportBlock block, MainDocumentPart mainPart, Body body)
    {
        var id = AddFootnote(mainPart, block.Content.RichText is { Count: > 0 } spans
            ? spans.Select(CreateSpanElement).ToList()
            : [new Run(new Text(block.Content.Text ?? "") { Space = SpaceProcessingModeValues.Preserve })]);

        var reference = new Run(
            new RunProperties(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript }),
            new FootnoteReference { Id = id });
        var host = body.LastChild switch
        {
            Paragraph p => p,
            Table t => t.Descendants<Paragraph>().LastOrDefault(),
            _ => null,
        };
        if (host is null)
        {
            host = new Paragraph();
            body.AppendChild(host);
        }
        host.AppendChild(reference);
    }

    /// <summary>
    /// A note in the footnotes part (made on first use), its mark then <paramref name="content"/>; returns its id.
    /// Shared by footnote blocks and \footnote in prose (17 Nov 2026, launch-bot #157).
    /// </summary>
    private static int AddFootnote(MainDocumentPart mainPart, IEnumerable<OpenXmlElement> content)
    {
        var part = mainPart.FootnotesPart ?? mainPart.AddNewPart<FootnotesPart>();
        if (part.Footnotes is null)
        {
            part.Footnotes = new Footnotes(
                new Footnote(new Paragraph(new Run(new SeparatorMark()))) { Type = FootnoteEndnoteValues.Separator, Id = -1 },
                new Footnote(new Paragraph(new Run(new ContinuationSeparatorMark()))) { Type = FootnoteEndnoteValues.ContinuationSeparator, Id = 0 });
        }
        var id = part.Footnotes.Elements<Footnote>().Select(f => (int)(f.Id?.Value ?? 0)).DefaultIfEmpty(0).Max() + 1;

        var text = new Paragraph(new Run(
            new RunProperties(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript }),
            new FootnoteReferenceMark()));
        text.AppendChild(new Run(new Text(" ") { Space = SpaceProcessingModeValues.Preserve }));
        foreach (var element in content) text.AppendChild(element);
        part.Footnotes.AppendChild(new Footnote(text) { Id = id });
        return id;
    }

    /// <summary>
    /// The marks <see cref="CreateSpanElement"/> made for footnote spans, each waiting for its note: keyed by
    /// the mark itself, so this singleton service keeps nothing between exports (17 Nov 2026, launch-bot #157).
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FootnoteReference, List<ExportRichTextSpan>> PendingFootnotes = new();

    /// <summary>The runs <see cref="CreateRun"/> made for link spans, each with its address (launch-bot #198).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Run, string> PendingLinks = new();

    /// <summary>
    /// Wraps the link runs in <paramref name="element"/> in w:hyperlink with an external relationship, one hyperlink for
    /// the runs of one link side by side. The .docx kept every link's text and none of its address (launch-bot #198,
    /// 18 Nov 2026). An address Word can't take as a URL stays plain text.
    /// </summary>
    private static void AddPendingLinks(OpenXmlElement element, MainDocumentPart mainPart)
    {
        foreach (var run in element.Descendants<Run>().ToList())
        {
            if (!PendingLinks.TryGetValue(run, out var address)) continue;
            PendingLinks.Remove(run);
            if (run.Parent is null || !Uri.TryCreate(address, UriKind.Absolute, out var uri)) continue;
            var relId = mainPart.HyperlinkRelationships.FirstOrDefault(r => r.Uri.OriginalString == uri.OriginalString)?.Id
                ?? mainPart.AddHyperlinkRelationship(uri, true).Id;
            if (run.PreviousSibling() is Hyperlink previous && previous.Id?.Value == relId)
            {
                run.Remove();
                previous.Append(run);
                continue;
            }
            var hyperlink = new Hyperlink { Id = relId, History = true };
            run.InsertBeforeSelf(hyperlink);
            run.Remove();
            hyperlink.Append(run);
        }
    }

    /// <summary>Writes the notes of the footnote marks in <paramref name="element"/> and gives the marks their ids.</summary>
    private void AddPendingFootnotes(OpenXmlElement element, MainDocumentPart mainPart)
    {
        foreach (var reference in element.Descendants<FootnoteReference>().ToList())
        {
            if (!PendingFootnotes.TryGetValue(reference, out var spans)) continue;
            PendingFootnotes.Remove(reference);
            reference.Id = AddFootnote(mainPart, spans.Select(CreateSpanElement).ToList());
        }
    }

    // Arabic, Hebrew (and Syriac, Thaana…) letters, and their presentation forms.
    private static bool HasRightToLeftLetters(string text) =>
        text.Any(ch => ch is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF');

    /// <summary>
    /// A right-to-left document (Arabic, Hebrew) as Word reads one: every paragraph right to left (w:bidi), the
    /// runs holding its letters too (w:rtl), tables with their first column on the right (w:bidiVisual), as the
    /// PDF lays them out. Code and display equations stay left to right, as in the PDF. The file had none of
    /// these and Word opened the Arabic as left-aligned, left-to-right paragraphs (17 Nov 2026, launch-bot #155).
    /// </summary>
    private static void MarkRightToLeft(MainDocumentPart mainPart)
    {
        IEnumerable<OpenXmlElement> Roots()
        {
            if (mainPart.Document?.Body is { } b) yield return b;
            if (mainPart.FootnotesPart?.Footnotes is { } n) yield return n;
            foreach (var h in mainPart.HeaderParts) if (h.Header is { } x) yield return x;
            foreach (var f in mainPart.FooterParts) if (f.Footer is { } x) yield return x;
        }
        // A display equation: maths, and at most its number "(3)" beside it.
        static bool DisplayEquation(Paragraph p) =>
            p.ChildElements.Any(c => c.NamespaceUri == MathNs)
            && p.Elements<Run>().All(r => System.Text.RegularExpressions.Regex.IsMatch(r.InnerText, @"^\s*(\([^()]*\))?\s*$"));

        foreach (var root in Roots())
        {
            foreach (var p in root.Descendants<Paragraph>().ToList())
            {
                if (p.ParagraphProperties?.ParagraphStyleId?.Val?.Value == "Code" || DisplayEquation(p)) continue;
                // An English reference in an Arabic document reads left to right, as in the PDF: set right to left, Word
                // printed "… Codes. [1]" with its full stop at the wrong end (18 Nov 2026, launch-bot #154, #155).
                if (ReferenceParagraphs.TryGetValue(p, out _) && !HasRightToLeftLetters(p.InnerText)) continue;
                var pPr = p.ParagraphProperties ?? p.PrependChild(new ParagraphProperties());
                if (pPr.GetFirstChild<BiDi>() is null) pPr.Append(new BiDi());
                foreach (var r in p.Descendants<Run>())
                {
                    if (!HasRightToLeftLetters(r.InnerText)) continue;
                    var rPr = r.RunProperties ?? r.PrependChild(new RunProperties());
                    if (rPr.GetFirstChild<RightToLeftText>() is null) rPr.Append(new RightToLeftText());
                    // Word draws an Arabic run bold or italic only from w:bCs and w:iCs, so Arabic emphasis printed plain.
                    // Emphasis is bold in Arabic, as in the PDF (the owner, 18 Nov 2026, launch-bot #154): w:bCs for both.
                    var bold = rPr.GetFirstChild<Bold>();
                    var italic = rPr.GetFirstChild<Italic>();
                    if ((bold is not null || italic is not null) && rPr.GetFirstChild<BoldComplexScript>() is null)
                    {
                        // Schema order: w:b, w:bCs, w:i.
                        if (bold is not null) rPr.InsertAfter(new BoldComplexScript(), bold);
                        else rPr.InsertBefore(new BoldComplexScript(), italic!);
                    }
                }
            }
            // w:bidiVisual after w:tblStyle, w:tblpPr and w:tblOverlap (schema order).
            foreach (var tblPr in root.Descendants<TableProperties>().Where(t => t.GetFirstChild<BiDiVisual>() is null).ToList())
            {
                var before = tblPr.ChildElements.LastOrDefault(c => c is TableStyle or TablePositionProperties or TableOverlap);
                if (before is null) tblPr.PrependChild(new BiDiVisual());
                else tblPr.InsertAfter(new BiDiVisual(), before);
            }
        }
    }

    private IEnumerable<OpenXmlElement> ConvertTheorem(ExportBlock block)
    {
        var elements = new List<OpenXmlElement>();
        var content = block.Content;

        var theoremType = content.TheoremType ?? "theorem";
        var displayType = char.ToUpper(theoremType[0]) + theoremType[1..];
        var number = content.TheoremNumber;
        var title = content.Text; // title stored in Text
        var bodySpans = content.RichText;

        // Build header text: "Theorem 1 (Title)." A title with maths or marks comes as runs (CaptionRichText): its
        // maths a Word equation, its text bold like the rest of the header (MCP-115).
        var titleRuns = string.IsNullOrEmpty(title) ? null : content.CaptionRichText;
        var headerText = displayType;
        if (number.HasValue)
            headerText += $" {number.Value}";
        if (!string.IsNullOrEmpty(title) && titleRuns is null)
            headerText += $" ({title})";
        if (titleRuns is null) headerText += ".";

        // Theorem paragraph with left border (w:pBdr before w:ind: Word's schema order)
        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new ParagraphBorders(
            new LeftBorder { Val = BorderValues.Single, Size = 18, Color = "4472C4" }
        ));
        pPr.Append(new Indentation { Left = "360" });
        pPr.Append(new SpacingBetweenLines { Before = "120", After = "120" });
        para.Append(pPr);

        // Bold header run
        var headerRun = new Run();
        var headerProps = new RunProperties();
        headerProps.Append(new Bold());
        headerRun.Append(headerProps);
        headerRun.Append(new Text(headerText + (titleRuns is null ? " " : " (")) { Space = SpaceProcessingModeValues.Preserve });
        para.AppendChild(headerRun);
        if (titleRuns is not null)
        {
            foreach (var span in titleRuns)
            {
                if (!string.IsNullOrEmpty(span.Equation) || span.Footnote is not null) { para.AppendChild(CreateSpanElement(span)); continue; }
                var run = CreateRun(span);
                if (run.RunProperties is null) run.PrependChild(new RunProperties());
                if (!run.RunProperties!.Elements<Bold>().Any()) run.RunProperties.Append(new Bold());
                para.AppendChild(run);
            }
            para.AppendChild(new Run(new RunProperties(new Bold()), new Text("). ") { Space = SpaceProcessingModeValues.Preserve }));
        }

        // Body text in italic
        if (bodySpans != null && bodySpans.Count > 0)
        {
            foreach (var span in bodySpans)
            {
                // Maths is a Word equation, not italic LaTeX (13 Oct sweep: "g = \\SI{…}" in an abstract).
                if (!string.IsNullOrEmpty(span.Equation) || span.Footnote is not null) { para.AppendChild(CreateSpanElement(span)); continue; }
                var run = CreateRun(span);
                // Add italic to theorem body
                var existingProps = run.RunProperties;
                if (existingProps == null)
                {
                    existingProps = new RunProperties();
                    run.PrependChild(existingProps);
                }
                if (!existingProps.Elements<Italic>().Any())
                    existingProps.Append(new Italic());
                para.AppendChild(run);
            }
        }

        elements.Add(para);
        return elements;
    }

    /// <summary>
    /// Bibliography block — emit a "References" heading + one paragraph
    /// per resolved entry. Falls back to a placeholder line when entries
    /// aren't pre-resolved into the block content (the typical export
    /// path resolves these through BibliographyService before calling).
    /// Pre-fix this block hit the `_ =>` default and exported as a
    /// generic paragraph — caught by ExportHandlerCoverageTests.
    /// </summary>
    /// <summary>
    /// The References section.
    ///
    /// <para>This used to emit the heading and then the literal text
    /// "[Bibliography entries appended below]", on the stated assumption that
    /// "entries are appended at the document-conversion layer". No such layer
    /// existed. <see cref="ExportDocument.Bibliography"/> was populated from
    /// the database and then never read, so <b>every Word export silently
    /// dropped its references</b> — a 24-block paper with two cited works
    /// exported with no References section at all (2026-09-09).</para>
    ///
    /// <para>Entries are yielded one at a time rather than gathered into a
    /// list: a bibliography can run to hundreds of entries and there is no
    /// reason to hold them all while the caller is appending them anyway.</para>
    /// </summary>
    private IEnumerable<OpenXmlElement> ConvertBibliography(
        ExportOptions options, ExportDocument document)
    {
        if (!options.IncludeBibliography) yield break;

        yield return BibliographyHeading(document.Names.References);

        var entries = document.Bibliography;
        if (entries == null || entries.Count == 0)
        {
            // An empty References section is a real state — the author added
            // the block but has not cited anything yet — and saying so beats
            // a bare heading that looks like a rendering failure.
            yield return ItalicParagraph("No references yet.");
            yield break;
        }

        // Numbered entries keep the order their numbers give (citations print them); others sort by text.
        var ordered = entries.All(e => e.Number is not null)
            ? entries.OrderBy(e => e.Number)
            : entries.OrderBy(e => FormatBibliographyEntry(e), StringComparer.CurrentCultureIgnoreCase);
        foreach (var entry in ordered)
        {
            yield return BibliographyEntryParagraph(entry);
        }
    }

    // The heading in the document's language, "Références" (17 Nov 2026, launch-bot #156).
    private static Paragraph BibliographyHeading(string text)
    {
        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new SpacingBetweenLines { Before = "360", After = "180" });
        para.Append(pPr);
        var run = new Run();
        var runProps = new RunProperties();
        runProps.Append(new Bold());
        runProps.Append(new FontSize { Val = "32" }); // 16pt
        run.Append(runProps);
        run.Append(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        para.AppendChild(run);
        return para;
    }

    private static Paragraph ItalicParagraph(string text)
    {
        var para = new Paragraph();
        var run = new Run();
        var runProps = new RunProperties();
        runProps.Append(new Italic());
        run.Append(runProps);
        run.Append(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        para.AppendChild(run);
        return para;
    }

    /// <summary>A hanging-indent entry, the shape a reference list expects.</summary>
    private static Paragraph BibliographyEntryParagraph(ExportBibliographyEntry entry)
    {
        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new SpacingBetweenLines { After = "120" });
        pPr.Append(new Indentation { Left = "720", Hanging = "720" });
        para.Append(pPr);
        var label = entry.Number is int n ? $"[{n}] " : "";
        para.AppendChild(new Run(
            new Text(label + FormatBibliographyEntry(entry)) { Space = SpaceProcessingModeValues.Preserve }));
        ReferenceParagraphs.AddOrUpdate(para, entry);
        return para;
    }

    // The reference list's paragraphs: in a right-to-left document, one with no Arabic or Hebrew letter stays left to right
    // (MarkRightToLeft; 18 Nov 2026, launch-bot #154).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Paragraph, ExportBibliographyEntry> ReferenceParagraphs = new();

    /// <summary>
    /// One reference, rendered plainly: author, year, title, then whatever
    /// publication detail the entry carries.
    ///
    /// <para>A missing field is skipped rather than filled with a placeholder —
    /// an entry with only an author and a title should read like a short
    /// reference, not like a form with gaps. A mononym author ("Euclid") is
    /// left exactly as written; splitting it to initialise a given name that
    /// does not exist is what produced "Euclid, (c. 300 BCE)." on the web
    /// side.</para>
    /// </summary>
    internal static string FormatBibliographyEntry(ExportBibliographyEntry entry)
    {
        string Field(string name) =>
            entry.Fields.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v)
                ? v.Trim()
                : "";

        var parts = new List<string>(5);

        var author = Field("author");
        if (author.Length > 0) parts.Add(author);

        var year = Field("year");
        if (year.Length > 0) parts.Add($"({year})");

        var title = Field("title");
        if (title.Length > 0) parts.Add(title);

        // Whichever venue the entry type actually has.
        var venue = Field("journal");
        if (venue.Length == 0) venue = Field("booktitle");
        if (venue.Length == 0) venue = Field("publisher");
        if (venue.Length > 0) parts.Add(venue);

        var pages = Field("pages");
        if (pages.Length > 0) parts.Add($"pp. {pages}");

        // A reference written as text ("@cite[key] G. Strang — Introduction to…") is all note: print it as
        // written, as the PDF does. It printed only its key (MCP-98, LTX-84 and 85).
        var note = Field("note");
        if (parts.Count == 0 && note.Length > 0) return note;

        // Nothing usable at all: the cite key is the only honest label left,
        // and it at least lets the author find the entry they need to fix.
        if (parts.Count == 0) return entry.CiteKey;

        // A part that ends with its own full stop (an initial: "Young, L. C.") doesn't get a second.
        return string.Join(". ", parts.Select(p => p.TrimEnd('.'))) + ".";
    }

    // Word's schema order for paragraph and run properties (CT_PPrBase, CT_RPr). The writers append
    // them as they go, which Word tolerates and the schema doesn't (MCP-105: "unexpected child").
    private static readonly string[] ParagraphOrder =
    [
        "pStyle", "keepNext", "keepLines", "pageBreakBefore", "framePr", "widowControl", "numPr", "suppressLineNumbers",
        "pBdr", "shd", "tabs", "suppressAutoHyphens", "kinsoku", "wordWrap", "overflowPunct", "topLinePunct", "autoSpaceDE",
        "autoSpaceDN", "bidi", "adjustRightInd", "snapToGrid", "spacing", "ind", "contextualSpacing", "mirrorIndents",
        "suppressOverlap", "jc", "textDirection", "textAlignment", "textboxTightWrap", "outlineLvl", "divId", "cnfStyle",
        "rPr", "sectPr", "pPrChange",
    ];
    private static readonly string[] RunOrder =
    [
        "rStyle", "rFonts", "b", "bCs", "i", "iCs", "caps", "smallCaps", "strike", "dstrike", "outline", "shadow", "emboss",
        "imprint", "noProof", "snapToGrid", "vanish", "webHidden", "color", "spacing", "w", "kern", "position", "sz", "szCs",
        "highlight", "u", "effect", "bdr", "shd", "fitText", "vertAlign", "rtl", "cs", "em", "lang", "eastAsianLayout",
        "specVanish", "oMath",
    ];

    private static void SchemaOrder(MainDocumentPart mainPart)
    {
        static void Sort(OpenXmlElement props, string[] order)
        {
            var children = props.ChildElements.ToList();
            var sorted = children.OrderBy(c => { var i = Array.IndexOf(order, c.LocalName); return i < 0 ? order.Length : i; }).ToList();
            if (children.SequenceEqual(sorted)) return;
            props.RemoveAllChildren();
            foreach (var c in sorted) props.AppendChild(c);
        }
        IEnumerable<OpenXmlElement> Roots()
        {
            if (mainPart.Document is { } d) yield return d;
            foreach (var h in mainPart.HeaderParts) if (h.Header is { } x) yield return x;
            foreach (var f in mainPart.FooterParts) if (f.Footer is { } x) yield return x;
            if (mainPart.FootnotesPart?.Footnotes is { } n) yield return n;
        }
        foreach (var root in Roots())
        {
            foreach (var p in root.Descendants<ParagraphProperties>().ToList()) Sort(p, ParagraphOrder);
            foreach (var r in root.Descendants<RunProperties>().ToList()) Sort(r, RunOrder);
        }
        if (mainPart.StyleDefinitionsPart?.Styles is { } styles)
        {
            foreach (var p in styles.Descendants<StyleParagraphProperties>().ToList()) Sort(p, ParagraphOrder);
            foreach (var r in styles.Descendants<StyleRunProperties>().ToList()) Sort(r, RunOrder);
        }
    }

    /// <summary>
    /// A front or back matter block: its title as an unnumbered heading, then its text; a dedication
    /// centred in italics without a heading, as the LaTeX export prints them.
    /// </summary>
    private IEnumerable<OpenXmlElement> ConvertMatter(ExportBlock block)
    {
        var content = block.Content;
        var dedication = content.Variant == "dedication";
        if (!dedication && !string.IsNullOrWhiteSpace(content.Text))
            yield return new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                new Run(new Text(content.Text) { Space = SpaceProcessingModeValues.Preserve }));
        if (content.RichText is not { Count: > 0 } spans) yield break;
        var para = new Paragraph();
        if (dedication)
            para.Append(new ParagraphProperties(new Justification { Val = JustificationValues.Center }, new SpacingBetweenLines { Before = "480", After = "480" }));
        foreach (var span in spans)
        {
            if (dedication && string.IsNullOrEmpty(span.Equation)) span.Italic = true;
            para.AppendChild(CreateSpanElement(span));
        }
        yield return para;
    }

    /// <summary>
    /// The running header and footer: left, centre and right slots on one line (centre and right tab
    /// stops), as fancyhdr prints them, with the page number in the first free footer slot unless page
    /// numbering is off. The .docx had neither (MCP-105).
    /// </summary>
    private static void AddHeaderFooter(MainDocumentPart mainPart, SectionProperties section, ExportDocument document)
    {
        // The page number goes in the slot named by pageAt ("left", "center", "right"), or nowhere.
        static Paragraph Line(string? left, string? center, string? right, string? pageAt, bool roman)
        {
            var para = new Paragraph(new ParagraphProperties(new Tabs(
                new TabStop { Val = TabStopValues.Center, Position = 4513 },
                new TabStop { Val = TabStopValues.Right, Position = 9026 })));
            void Add(string? text, string slot)
            {
                if (pageAt == slot) para.Append(new SimpleField(new Run(new Text("1"))) { Instruction = roman ? " PAGE \\* roman " : " PAGE " });
                else if (!string.IsNullOrEmpty(text)) para.Append(new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
            }
            Add(left, "left");
            para.Append(new Run(new TabChar()));
            Add(center, "center");
            para.Append(new Run(new TabChar()));
            Add(right, "right");
            return para;
        }

        var hasHeader = !string.IsNullOrWhiteSpace(document.HeaderLeft) || !string.IsNullOrWhiteSpace(document.HeaderCenter) || !string.IsNullOrWhiteSpace(document.HeaderRight);
        if (hasHeader)
        {
            var header = mainPart.AddNewPart<HeaderPart>();
            header.Header = new Header(Line(document.HeaderLeft, document.HeaderCenter, document.HeaderRight, null, false));
            // References come first in w:sectPr (schema order), before the page size.
            section.InsertAt(new HeaderReference { Type = HeaderFooterValues.Default, Id = mainPart.GetIdOfPart(header) }, 0);
        }

        var hasFooter = !string.IsNullOrWhiteSpace(document.FooterLeft) || !string.IsNullOrWhiteSpace(document.FooterCenter) || !string.IsNullOrWhiteSpace(document.FooterRight);
        var numbering = (document.PageNumbering ?? "arabic").Trim().ToLowerInvariant();
        // The page number in the first free footer slot, centre, right, left, as the LaTeX export puts it
        // (LaTeXPreambleBuilder): a centre slot took it away, where the PDF prints it on the right (MCP-105).
        var pageAt = numbering == "none" ? null
            : string.IsNullOrWhiteSpace(document.FooterCenter) ? "center"
            : string.IsNullOrWhiteSpace(document.FooterRight) ? "right"
            : string.IsNullOrWhiteSpace(document.FooterLeft) ? "left"
            : null;
        if (!hasFooter && pageAt is null) return;
        var footer = mainPart.AddNewPart<FooterPart>();
        footer.Footer = new Footer(Line(document.FooterLeft, document.FooterCenter, document.FooterRight, pageAt, numbering == "roman"));
        section.InsertAt(new FooterReference { Type = HeaderFooterValues.Default, Id = mainPart.GetIdOfPart(footer) }, hasHeader ? 1 : 0);
    }

    /// <summary>
    /// The title block: title, then author, then date, centred.
    ///
    /// <para>There was no case for this at all — neither here nor in the
    /// mapper — so a paper exported to Word beginning at its abstract, with no
    /// title and its author absent from the file entirely.</para>
    ///
    /// <para><c>\today</c> is resolved to the current date, matching what
    /// LaTeX would typeset. Any other date is emitted exactly as written; an
    /// author writing "Spring 2026" means it.</para>
    /// </summary>
    private IEnumerable<OpenXmlElement> ConvertTitle(ExportBlock block)
    {
        var content = block.Content;

        var title = content.Text;
        if (!string.IsNullOrWhiteSpace(title) || content.CaptionRichText is { Count: > 0 })
        {
            var para = CentredParagraph(title ?? "", sizeHalfPoints: "40", bold: true, spaceAfter: "120");
            para.ParagraphProperties!.PrependChild(new ParagraphStyleId { Val = "Title" });
            // A title with inline maths comes as runs (CaptionRichText, 4 Dec 2026): each formula a Word equation at the
            // title's size, the words around it bold at that size, as the plain title is.
            if (content.CaptionRichText is { Count: > 0 } runs)
            {
                foreach (var run in para.Elements<Run>().ToList()) run.Remove();
                foreach (var span in runs) para.AppendChild(TitleSpan(span, "40"));
            }
            yield return para;
        }

        if (!string.IsNullOrWhiteSpace(content.Author))
            yield return CentredParagraph(content.Author, sizeHalfPoints: "24", bold: false, spaceAfter: "60");

        var date = ResolveDate(content.DateText, content.Date);
        if (!string.IsNullOrWhiteSpace(date))
            yield return CentredParagraph(date, sizeHalfPoints: "22", bold: false, spaceAfter: "240");
    }

    /// <summary>
    /// The title a PDF prints when the document has no Title block: the PDF always typesets \maketitle, from the
    /// document's name and \today (LaTeXExportService.AppendFrontMatter), so Word printed neither the title nor the
    /// date of such a document (the launch bot's #110, 14 Nov 2026). Nothing when a Title block exists, when the
    /// document has no name, or when its first block is a heading that already says it (the PDF drops that heading).
    /// </summary>
    internal IEnumerable<OpenXmlElement> ImpliedTitle(ExportDocument document)
    {
        var name = document.Title?.Trim();
        if (string.IsNullOrEmpty(name)) return [];
        if (document.Blocks.Any(b => string.Equals(b.Type, "title", StringComparison.OrdinalIgnoreCase))) return [];
        var first = document.Blocks.FirstOrDefault();
        if (first is not null && string.Equals(first.Type, "heading", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Normalise(first.Content.Text), Normalise(name), StringComparison.OrdinalIgnoreCase))
            return [];
        return ConvertTitle(new ExportBlock { Type = "title", Content = new ExportBlockContent { Text = name, DateText = @"\today" } }).ToList();

        static string Normalise(string? text) => System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
    }

    /// <summary>\today means "when this was typeset"; anything else is verbatim.</summary>
    internal static string? ResolveDate(string? dateText, DateTime? date)
    {
        var written = dateText?.Trim();
        if (string.Equals(written, @"\today", StringComparison.OrdinalIgnoreCase))
            return DateTime.Now.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(written)) return written;
        return date?.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A title's run or formula, at the title's size; its words bold.</summary>
    private OpenXmlElement TitleSpan(ExportRichTextSpan span, string sizeHalfPoints)
    {
        var element = CreateSpanElement(span);
        if (element is DocumentFormat.OpenXml.Math.OfficeMath maths)
        {
            // w:rPr inside each m:r, after its m:rPr (the schema's order).
            foreach (var mathRun in maths.Descendants<DocumentFormat.OpenXml.Math.Run>())
            {
                if (mathRun.GetFirstChild<RunProperties>() is { } own) { own.FontSize ??= new FontSize { Val = sizeHalfPoints }; continue; }
                var rPr = new RunProperties(new FontSize { Val = sizeHalfPoints });
                if (mathRun.GetFirstChild<DocumentFormat.OpenXml.Math.RunProperties>() is { } mPr) mPr.InsertAfterSelf(rPr);
                else mathRun.PrependChild(rPr);
            }
            return maths;
        }
        if (element is Run run && span.Footnote is null)
        {
            run.RunProperties ??= new RunProperties();
            run.RunProperties.Bold ??= new Bold();
            run.RunProperties.FontSize ??= new FontSize { Val = sizeHalfPoints };
        }
        return element;
    }

    private static Paragraph CentredParagraph(
        string text, string sizeHalfPoints, bool bold, string spaceAfter)
    {
        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new Justification { Val = JustificationValues.Center });
        pPr.Append(new SpacingBetweenLines { After = spaceAfter });
        para.Append(pPr);

        var run = new Run();
        var runProps = new RunProperties();
        if (bold) runProps.Append(new Bold());
        runProps.Append(new FontSize { Val = sizeHalfPoints });
        run.Append(runProps);
        run.Append(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        para.AppendChild(run);
        return para;
    }

    private IEnumerable<OpenXmlElement> ConvertAbstract(ExportBlock block, ExportNames? names = null)
    {
        var elements = new List<OpenXmlElement>();
        var content = block.Content;

        // "Abstract" heading
        var headingPara = new Paragraph();
        var headingPPr = new ParagraphProperties();
        headingPPr.Append(new Justification { Val = JustificationValues.Center });
        headingPPr.Append(new SpacingBetweenLines { Before = "240", After = "120" });
        headingPara.Append(headingPPr);

        var headingRun = new Run();
        var headingRunProps = new RunProperties();
        headingRunProps.Append(new Bold());
        headingRunProps.Append(new FontSize { Val = "28" }); // 14pt
        headingRun.Append(headingRunProps);
        // In the document's language, "Résumé" (17 Nov 2026, launch-bot #156).
        headingRun.Append(new Text(names?.Abstract ?? "Abstract") { Space = SpaceProcessingModeValues.Preserve });
        headingPara.AppendChild(headingRun);
        elements.Add(headingPara);

        // Body paragraph in italic
        var bodyPara = new Paragraph();
        var bodyPPr = new ParagraphProperties();
        bodyPPr.Append(new Indentation { Left = "720", Right = "720" });
        bodyPara.Append(bodyPPr);

        if (content.RichText != null && content.RichText.Count > 0)
        {
            foreach (var span in content.RichText)
            {
                // Maths is a Word equation, not italic LaTeX (13 Oct sweep: "g = \\SI{…}" in an abstract).
                if (!string.IsNullOrEmpty(span.Equation) || span.Footnote is not null) { bodyPara.AppendChild(CreateSpanElement(span)); continue; }
                var run = CreateRun(span);
                var existingProps = run.RunProperties;
                if (existingProps == null)
                {
                    existingProps = new RunProperties();
                    run.PrependChild(existingProps);
                }
                if (!existingProps.Elements<Italic>().Any())
                    existingProps.Append(new Italic());
                bodyPara.AppendChild(run);
            }
        }
        else if (!string.IsNullOrEmpty(content.Text))
        {
            var run = new Run();
            run.Append(new RunProperties(new Italic()));
            run.Append(new Text(content.Text) { Space = SpaceProcessingModeValues.Preserve });
            bodyPara.AppendChild(run);
        }

        elements.Add(bodyPara);
        return elements;
    }

    private IEnumerable<OpenXmlElement> ConvertPageBreak()
    {
        var para = new Paragraph();
        var run = new Run();
        run.Append(new Break { Type = BreakValues.Page });
        para.AppendChild(run);
        return [para];
    }

    private IEnumerable<OpenXmlElement> ConvertTableOfContents(ExportBlock block, ExportNames? names = null)
    {
        var elements = new List<OpenXmlElement>();

        // TOC heading
        var headingPara = new Paragraph();
        var headingPPr = new ParagraphProperties();
        headingPPr.Append(new ParagraphStyleId { Val = "TOCHeading" });
        headingPara.Append(headingPPr);
        // No title of the author's: the document's language's, "Table des matières" (17 Nov 2026, launch-bot #156).
        headingPara.AppendChild(new Run(new Text(string.IsNullOrWhiteSpace(block.Content?.Text) ? names?.Contents ?? "Contents" : block.Content.Text)));
        elements.Add(headingPara);

        // TOC field
        var tocPara = new Paragraph();
        var fldBegin = new Run(new FieldChar { FieldCharType = FieldCharValues.Begin });
        var fldCode = new Run(new FieldCode(" TOC \\o \"1-3\" \\h \\z ") { Space = SpaceProcessingModeValues.Preserve });
        var fldSeparate = new Run(new FieldChar { FieldCharType = FieldCharValues.Separate });
        var fldText = new Run(new Text("Right-click to update field.") { Space = SpaceProcessingModeValues.Preserve });
        var fldEnd = new Run(new FieldChar { FieldCharType = FieldCharValues.End });

        tocPara.Append(fldBegin);
        tocPara.Append(fldCode);
        tocPara.Append(fldSeparate);
        tocPara.Append(fldText);
        tocPara.Append(fldEnd);
        elements.Add(tocPara);

        return elements;
    }

    private IEnumerable<OpenXmlElement> ConvertAlgorithm(ExportBlock block)
    {
        var content = block.Content;

        // Add caption before the code block
        var elements = new List<OpenXmlElement>();
        if (!string.IsNullOrEmpty(content.Caption))
        {
            var captionPara = new Paragraph();
            var captionPPr = new ParagraphProperties();
            captionPPr.Append(new SpacingBetweenLines { Before = "120", After = "60" });
            captionPara.Append(captionPPr);
            if (content.CaptionNumber is int n)
                captionPara.AppendChild(new Run(new RunProperties(new Bold()), new Text($"Algorithm {n} ") { Space = SpaceProcessingModeValues.Preserve }));

            if (content.CaptionRichText is { Count: > 0 } runs)
            {
                foreach (var span in runs)
                {
                    if (string.IsNullOrEmpty(span.Equation)) span.Bold = true;
                    captionPara.AppendChild(CreateSpanElement(span));
                }
            }
            else
            {
                var captionRun = new Run();
                captionRun.Append(new RunProperties(new Bold()));
                captionRun.Append(new Text(content.Caption) { Space = SpaceProcessingModeValues.Preserve });
                captionPara.AppendChild(captionRun);
            }
            elements.Add(captionPara);
        }

        // One paragraph per line, in the code style. A line's $…$ is maths: it printed as source,
        // "while $B_i \neq \emptyset$" (MCP-116, retested 14 Nov), while the PDF typesets it.
        foreach (var line in (content.Code ?? content.Text ?? "").Split('\n'))
        {
            var para = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Code" }));
            foreach (var (text, isMaths) in AlgorithmLineParts(line))
            {
                if (isMaths) para.AppendChild(CreateSpanElement(new ExportRichTextSpan { Equation = text }));
                else para.AppendChild(new Run(
                    new RunProperties(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" }),
                    new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
            }
            elements.Add(para);
        }
        return elements;
    }

    /// <summary>A line's plain stretches and its <c>$…$</c> maths, in order. An unpaired or escaped <c>$</c> stays text.</summary>
    internal static IEnumerable<(string Text, bool IsMaths)> AlgorithmLineParts(string line)
    {
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(line, @"(?<!\\)\$(?<m>[^$]+?)(?<!\\)\$"))
        {
            if (m.Index > at) yield return (line[at..m.Index], false);
            yield return (m.Groups["m"].Value, true);
            at = m.Index + m.Length;
        }
        if (at < line.Length || line.Length == 0) yield return (line[at..], false);
    }

    private IEnumerable<OpenXmlElement> ConvertCallout(ExportBlock block)
    {
        var content = block.Content;
        var title = content.Text; // title in Text
        var bodySpans = content.RichText;

        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new ParagraphBorders(
            new LeftBorder { Val = BorderValues.Single, Size = 24, Color = "70AD47" }
        ));
        pPr.Append(new Indentation { Left = "720" });
        pPr.Append(new SpacingBetweenLines { Before = "120", After = "120" });
        pPr.Append(new Shading { Val = ShadingPatternValues.Clear, Fill = "F0FFF0" });
        para.Append(pPr);

        // Bold title
        if (!string.IsNullOrEmpty(title))
        {
            var titleRun = new Run();
            titleRun.Append(new RunProperties(new Bold()));
            titleRun.Append(new Text(title + " ") { Space = SpaceProcessingModeValues.Preserve });
            para.AppendChild(titleRun);
        }

        // Body
        if (bodySpans != null && bodySpans.Count > 0)
        {
            foreach (var span in bodySpans)
            {
                para.AppendChild(CreateSpanElement(span));
            }
        }

        return [para];
    }

    private IEnumerable<OpenXmlElement> ConvertFootnote(ExportBlock block, MainDocumentPart mainPart)
    {
        // Footnotes in OpenXML require a FootnotesPart. For simplicity,
        // render as a superscript reference with the footnote text inline.
        var content = block.Content;
        var text = content.Text ?? "";

        var para = new Paragraph();
        var pPr = new ParagraphProperties();
        pPr.Append(new Indentation { Left = "360" });
        para.Append(pPr);

        // Footnote marker
        var markerRun = new Run();
        markerRun.Append(new RunProperties(
            new VerticalTextAlignment { Val = VerticalPositionValues.Superscript },
            new FontSize { Val = "18" }
        ));
        markerRun.Append(new Text("*") { Space = SpaceProcessingModeValues.Preserve });
        para.AppendChild(markerRun);

        // Footnote text
        if (content.RichText != null && content.RichText.Count > 0)
        {
            foreach (var span in content.RichText)
            {
                para.AppendChild(CreateSpanElement(span));
            }
        }
        else
        {
            var textRun = new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            para.AppendChild(textRun);
        }

        return [para];
    }

    private Run CreateRun(ExportRichTextSpan span)
    {
        var run = new Run();
        var runProps = new RunProperties();
        if (!string.IsNullOrWhiteSpace(span.Link)) PendingLinks.AddOrUpdate(run, span.Link);

        if (span.Bold)
            runProps.Append(new Bold());
        if (span.Italic)
            runProps.Append(new Italic());
        if (span.Underline)
            runProps.Append(new Underline { Val = UnderlineValues.Single });
        if (span.Strikethrough)
            runProps.Append(new Strike());
        if (span.Superscript)
            runProps.Append(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript });
        if (span.Subscript)
            runProps.Append(new VerticalTextAlignment { Val = VerticalPositionValues.Subscript });

        if (!string.IsNullOrEmpty(span.Color))
        {
            var color = span.Color.TrimStart('#');
            runProps.Append(new Color { Val = color });
        }

        if (!string.IsNullOrEmpty(span.FontSize))
        {
            // Convert pt to half-points
            if (double.TryParse(span.FontSize.Replace("pt", ""), out var pts))
            {
                runProps.Append(new FontSize { Val = ((int)(pts * 2)).ToString() });
            }
        }

        if (!string.IsNullOrEmpty(span.FontFamily))
        {
            runProps.Append(new RunFonts { Ascii = span.FontFamily, HighAnsi = span.FontFamily });
        }

        if (!string.IsNullOrEmpty(span.Highlight))
        {
            // Enum.TryParse<HighlightColorValues> used to sit here. In
            // DocumentFormat.OpenXml 3.x HighlightColorValues is a readonly
            // struct, not an enum, so that call threw
            //   System.ArgumentException: Type provided must be an Enum
            // at runtime -- and because it threw rather than returned false,
            // ONE highlighted word aborted the export of the whole document.
            var highlight = ParseHighlight(span.Highlight);
            if (highlight is not null)
            {
                runProps.Append(new Highlight { Val = highlight });
            }
        }

        if (runProps.HasChildren)
        {
            run.Append(runProps);
        }

        run.Append(new Text(span.Text) { Space = SpaceProcessingModeValues.Preserve });

        // A link reads as one: Word's blue, underlined (launch-bot #198). The typed setters keep the schema's order.
        if (!string.IsNullOrWhiteSpace(span.Link))
        {
            var linkProps = run.RunProperties ?? run.PrependChild(new RunProperties());
            linkProps.Color ??= new Color { Val = "0563C1" };
            linkProps.Underline ??= new Underline { Val = UnderlineValues.Single };
        }

        return run;
    }

    /// <summary>
    /// Returns either a Run (text span) or an inline m:oMath element (equation span).
    /// Use this instead of CreateRun when spans may contain inline equations.
    /// </summary>
    private OpenXmlElement CreateSpanElement(ExportRichTextSpan span)
    {
        // A \footnote in prose: its mark here, its note written once the paragraph is in the body
        // (AddPendingFootnotes). It printed in brackets inside the paragraph (17 Nov 2026, launch-bot #157).
        if (span.Footnote is not null)
        {
            var reference = new FootnoteReference { Id = 0 };
            PendingFootnotes.AddOrUpdate(reference, span.Footnote);
            return new Run(new RunProperties(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript }), reference);
        }
        if (!string.IsNullOrEmpty(span.Equation) && _latexToOmmlConverter != null)
        {
            var (omml, success, _) = _latexToOmmlConverter.Convert(span.Equation);
            if (success && !string.IsNullOrEmpty(omml))
            {
                try
                {
                    // Build the element from its XML directly. The previous
                    // approach set InnerXml on a throwaway Paragraph and lifted
                    // FirstChild out of it — but the strongly-typed Paragraph
                    // does not materialise m:oMath as a child, so FirstChild was
                    // null every time and every inline equation fell through to
                    // the "$latex$" fallback below. A 24-block paper exported
                    // with its inline maths as literal "$a^2 + b^2 = c^2$"
                    // (2026-09-09), while display equations — which take the
                    // ConvertEquation path and never extract a child — came out
                    // as proper Word equations.
                    return new DocumentFormat.OpenXml.Math.OfficeMath(omml);
                }
                catch { /* fall through */ }
            }
            // Fallback: render as $latex$ text
            return new Run(new Text($"${span.Equation}$") { Space = SpaceProcessingModeValues.Preserve });
        }
        return CreateRun(span);
    }
}

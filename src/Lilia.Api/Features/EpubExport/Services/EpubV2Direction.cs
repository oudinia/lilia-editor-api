using System.Text;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// Text direction for the EPUB (4 Dec 2026, the reader check: an Arabic book's English paragraphs were laid out right to
/// left). A paragraph's direction is its first strong character's, as the Unicode bidirectional algorithm reads it; a run
/// of the other direction inside it (an English phrase in an Arabic sentence, an Arabic word in an English one) is
/// wrapped in a <c>span dir</c>, so its neutral characters (spaces, punctuation, digits between its words) stay with it.
/// </summary>
public static class EpubV2Direction
{
    /// <summary>+1 a right-to-left letter (Hebrew, Arabic, Syriac, Thaana, N'Ko…), -1 any other letter, 0 neutral
    /// (spaces, punctuation, digits, Arabic-Indic digits).</summary>
    public static int Strength(char c)
    {
        int u = c;
        if (u is >= 0x0660 and <= 0x0669 or >= 0x06F0 and <= 0x06F9) return 0;
        if (u is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFC) return char.IsLetter(c) ? 1 : 0;
        return char.IsLetter(c) ? -1 : 0;
    }

    /// <summary>The first strong direction in a string: true right to left, false left to right, null none.</summary>
    public static bool? FirstStrong(string? text)
    {
        if (text is null) return null;
        foreach (var c in text)
            if (Strength(c) is var d and not 0) return d > 0;
        return null;
    }

    /// <summary>The first strong direction of inline nodes' text: maths, references, citations and notes are left out
    /// (a formula's letters are not the paragraph's language).</summary>
    public static bool? FirstStrong(IEnumerable<EpubV2InlineNode> nodes)
    {
        foreach (var n in nodes)
        {
            var d = n switch
            {
                EpubV2InlineText t => FirstStrong(t.Text),
                EpubV2InlineMark m => FirstStrong(m.Children),
                EpubV2InlineLink l => FirstStrong(l.Children),
                _ => null,
            };
            if (d is not null) return d;
        }
        return null;
    }

    /// <summary>
    /// Text in a paragraph of direction <paramref name="rtl"/>, escaped, each run of the other direction in a
    /// <c>span dir</c>: from its first strong character to its last, with what lies between (spaces, punctuation, digits).
    /// Text without the other direction is written as it is. <paramref name="langAttributes"/>: the runs' language, when the
    /// block knows it (spanLang, 4 Dec 2026).
    /// </summary>
    public static string Write(string text, bool rtl, string? langAttributes = null)
    {
        var other = rtl ? -1 : 1;
        if (!text.Any(c => Strength(c) == other)) return EpubV2Xml.Text(text);
        var sb = new StringBuilder(text.Length + 32);
        var i = 0;
        while (i < text.Length)
        {
            if (Strength(text[i]) != other)
            {
                var start = i;
                while (i < text.Length && Strength(text[i]) != other) i++;
                sb.Append(EpubV2Xml.Text(text[start..i]));
                continue;
            }
            // A run: up to the last character of the other direction before one of the paragraph's own.
            var runStart = i;
            var last = i;
            while (i < text.Length && Strength(text[i]) != -other)
            {
                if (Strength(text[i]) == other) last = i;
                i++;
            }
            sb.Append("<span dir=\"").Append(rtl ? "ltr" : "rtl").Append('"');
            if (!string.IsNullOrEmpty(langAttributes)) sb.Append(' ').Append(langAttributes);
            sb.Append('>').Append(EpubV2Xml.Text(text[runStart..(last + 1)])).Append("</span>");
            i = last + 1;
        }
        return sb.ToString();
    }
}

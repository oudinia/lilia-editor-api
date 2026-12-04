using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Import.Services;

/// <summary>
/// TeX's text accents (<c>\r{a}</c>, <c>\'e</c>, <c>\v s</c>, <c>\t{oo}</c> …) and <c>\char</c> (<c>\char64</c>,
/// <c>\char"41</c>, <c>\char'101</c>, <c>\char`\{</c>) as the characters they print.
/// <para>18 Nov 2026, launch-bot #169: <c>Ume\r{a}</c> imported as "Ume" in an amsart \thanks and "Umea" in the body, and
/// <c>{\tt \char`\{ann, bob\char`\}@example.org}</c> lost "{ann" and both braces (its backticks were read as a code span,
/// and the body no longer compiled).</para>
/// </summary>
internal static class TextAccents
{
    // \'e  \'{e}  \"{\i}  \r{a}  \r a  \t{oo}. A one-letter command (\r, \v …) needs a space or a brace after it, so \renewcommand
    // or \bar is not one.
    private static readonly Regex Accent = new(
        @"(?<!\\)\\(?:(?<m>['`^""~=.])\s*|(?<m>[uvHckdbtr])(?:\s+|(?=\{)))"
        + @"(?:\{\s*(?:\\(?<dot>[ij])(?![A-Za-z])\s*|(?<ch>\p{L}{1,2}))\s*\}|\\(?<dot>[ij])(?![A-Za-z])|(?<ch>[A-Za-z]))",
        RegexOptions.Compiled);

    // \char64, \char"41, \char'101, \char`\{, \char`a; TeX takes one space after the number with it.
    private static readonly Regex Char = new(
        @"(?<!\\)\\char\s*(?:(?<dec>\d+)|""(?<hex>[0-9A-Fa-f]+)|'(?<oct>[0-7]+)|`\\?(?<chr>[^\s]))\s?", RegexOptions.Compiled);

    private static readonly Regex CombiningCommand = new(@"(?<!\\)\\textcombining(?<name>[a-z]+)\s*\{\s*(?<ch>\p{L})\s*\}", RegexOptions.Compiled);

    // tipa's names for the marks it combines (\textcombiningacuteaccent{x}).
    private static readonly Dictionary<string, string> CombiningMarks = new(StringComparer.Ordinal)
    {
        ["acuteaccent"] = "\u0301", ["graveaccent"] = "\u0300", ["circumflexaccent"] = "\u0302", ["tilde"] = "\u0303",
        ["macron"] = "\u0304", ["breve"] = "\u0306", ["dotaccent"] = "\u0307", ["diaeresis"] = "\u0308",
        ["ringabove"] = "\u030A", ["doubleacuteaccent"] = "\u030B", ["caron"] = "\u030C", ["dotbelow"] = "\u0323",
        ["cedilla"] = "\u0327", ["ogonek"] = "\u0328", ["macronbelow"] = "\u0331", ["tildebelow"] = "\u0330",
    };

    private static readonly Dictionary<char, char> Marks = new()
    {
        ['\''] = '́', ['`'] = '̀', ['^'] = '̂', ['"'] = '̈', ['~'] = '̃', ['='] = '̄',
        ['.'] = '̇', ['u'] = '̆', ['v'] = '̌', ['H'] = '̋', ['c'] = '̧', ['k'] = '̨',
        ['r'] = '̊', ['d'] = '̣', ['b'] = '̱', ['t'] = '͡',
    };

    /// <summary>
    /// <paramref name="text"/> with its accents and <c>\char</c>s as characters. A brace from <c>\char</c> comes back escaped
    /// (<c>\{</c>), as do <c>&amp; % # _ $</c>. Every accent is a character (4 Dec 2026: one pdflatex can't print, \d{o}, was
    /// kept as LaTeX; a document holding such a character is compiled with LuaLaTeX now). With <paramref name="keep"/> (the
    /// body), a <c>\char</c> that isn't a plain one goes through it as LaTeX to set aside.
    /// </summary>
    public static string Resolve(string text, Func<string, string>? keep = null)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\\') < 0) return text;
        text = Char.Replace(text, m =>
        {
            int code;
            if (m.Groups["chr"].Success) code = m.Groups["chr"].Value[0];
            else if (m.Groups["hex"].Success) code = Convert.ToInt32(m.Groups["hex"].Value, 16);
            else if (m.Groups["oct"].Success) code = Convert.ToInt32(m.Groups["oct"].Value, 8);
            else if (!int.TryParse(m.Groups["dec"].Value, out code)) return m.Value;
            return code switch
            {
                '{' or '}' or '&' or '%' or '#' or '_' or '$' => "\\" + (char)code,
                >= 32 and <= 126 and not ('\\' or '^' or '~' or '`') => ((char)code).ToString(),
                _ when keep is not null => keep($@"\char{code} "),
                >= 32 and <= 126 => ((char)code).ToString(),
                _ => m.Value,
            };
        });
        // TeX's ^^^^0301 (four hex digits, XeTeX and LuaTeX's way of writing any character) and tipa's
        // \textcombining…{x}: the character, and the letter with its mark (4 Dec 2026, the tester's stress batch).
        text = Regex.Replace(text, @"\^\^\^\^([0-9a-fA-F]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        text = CombiningCommand.Replace(text, m => CombiningMarks.TryGetValue(m.Groups["name"].Value, out var mark)
            ? (m.Groups["ch"].Value + mark).Normalize(NormalizationForm.FormC)
            : m.Value);
        // Innermost first: \~{\^e} is ê, then ễ.
        for (var pass = 0; pass < 3; pass++)
        {
            var before = text;
            text = Accent.Replace(text, m =>
            {
                var mark = m.Groups["m"].Value[0];
                var letters = m.Groups["dot"].Success ? m.Groups["dot"].Value : m.Groups["ch"].Value;
                if (letters.Length == 2 && mark != 't') return m.Value;
                if (mark == 't' && letters.Length != 2) return m.Value;
                var written = m.Groups["dot"].Success ? @"\" + letters : letters;
                var composed = mark == 't'
                    ? letters[0] + "͡" + letters[1]
                    : (letters + Marks[mark]).Normalize(NormalizationForm.FormC);
                // As the character, whatever pdflatex can print (4 Dec 2026, the tester's stress batch: \'{x} and \d{o} stayed
                // raw): a document holding one pdflatex can't print is compiled with LuaLaTeX (UnicodeFacesText).
                return composed;
            });
            if (text == before) break;
        }
        return text;
    }
}

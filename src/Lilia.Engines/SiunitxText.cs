using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Engines;

/// <summary>
/// siunitx's units and numbers as plain text, for the formats that are not LaTeX: the Word export (<see cref="ProseLatex"/>)
/// and the EPUB export's prose. One table for both (12 Dec 2026, the tester's French EPUB: the EPUB kept a second, shorter
/// table without <c>\celsius</c>, so <c>Température (\si{\celsius})</c> read "Température (celsius)").
///
/// <para>As siunitx prints them by default: a prefix joins its unit (<c>\kilo\metre</c> → km), two units are kept apart by
/// a narrow no-break space (<c>\newton\metre</c> → N m), <c>\per</c> is a slash, powers are superscripts (<c>\squared</c>,
/// <c>\square</c>, <c>\tothe{4}</c>), and a number is kept off its unit by a space except before a plain angle
/// (<c>\SI{30}{\degree}</c> → 30°). A unit macro this table doesn't know is written as its name, without the backslash.</para>
/// </summary>
public static class SiunitxText
{
    /// <summary>Between two units (siunitx's <c>inter-unit-product</c>, a thin space): a narrow no-break space.</summary>
    public const string UnitProduct = "\u202F";

    private static readonly Dictionary<string, string> UnitSymbols = new(StringComparer.Ordinal)
    {
        // SI base and derived units.
        ["metre"] = "m", ["meter"] = "m", ["second"] = "s", ["gram"] = "g", ["kilogram"] = "kg", ["kelvin"] = "K",
        ["ampere"] = "A", ["mole"] = "mol", ["candela"] = "cd",
        ["newton"] = "N", ["joule"] = "J", ["watt"] = "W", ["pascal"] = "Pa", ["hertz"] = "Hz", ["volt"] = "V",
        ["ohm"] = "Ω", ["coulomb"] = "C", ["farad"] = "F", ["tesla"] = "T", ["henry"] = "H", ["siemens"] = "S",
        ["weber"] = "Wb", ["becquerel"] = "Bq", ["gray"] = "Gy", ["sievert"] = "Sv", ["katal"] = "kat",
        ["lumen"] = "lm", ["lux"] = "lx", ["radian"] = "rad", ["steradian"] = "sr",
        ["degreeCelsius"] = "°C", ["celsius"] = "°C",
        // Accepted with the SI, and common others.
        ["litre"] = "L", ["liter"] = "L", ["minute"] = "min", ["hour"] = "h", ["day"] = "d", ["tonne"] = "t",
        ["hectare"] = "ha", ["electronvolt"] = "eV", ["dalton"] = "Da", ["atomicmassunit"] = "u", ["astronomicalunit"] = "au",
        ["degree"] = "°", ["arcminute"] = "′", ["arcsecond"] = "″", ["percent"] = "%",
        ["bar"] = "bar", ["mmHg"] = "mmHg", ["angstrom"] = "Å", ["barn"] = "b", ["knot"] = "kn", ["nauticalmile"] = "M",
        ["bel"] = "B", ["decibel"] = "dB", ["neper"] = "Np", ["molar"] = "M", ["molal"] = "m",
    };

    private static readonly Dictionary<string, string> Prefixes = new(StringComparer.Ordinal)
    {
        ["quecto"] = "q", ["ronto"] = "r", ["yocto"] = "y", ["zepto"] = "z", ["atto"] = "a", ["femto"] = "f", ["pico"] = "p",
        ["nano"] = "n", ["micro"] = "µ", ["milli"] = "m", ["centi"] = "c", ["deci"] = "d",
        ["deca"] = "da", ["deka"] = "da", ["hecto"] = "h", ["kilo"] = "k", ["mega"] = "M", ["giga"] = "G", ["tera"] = "T",
        ["peta"] = "P", ["exa"] = "E", ["zetta"] = "Z", ["yotta"] = "Y", ["ronna"] = "R", ["quetta"] = "Q",
    };

    private const string SuperDigits = "⁰¹²³⁴⁵⁶⁷⁸⁹";

    /// <summary>"2" → "²", "-1" → "⁻¹"; anything else (a letter) after a caret.</summary>
    public static string Superscript(string power)
    {
        var p = power.Trim().Replace("{", "").Replace("}", "");
        if (p.Length == 0) return "";
        if (!Regex.IsMatch(p, @"^[-+−]?\d+$")) return "^" + p;
        var sb = new StringBuilder();
        foreach (var c in p)
            sb.Append(c switch { '-' or '−' => '⁻', '+' => '⁺', _ => SuperDigits[c - '0'] });
        return sb.ToString();
    }

    private static readonly Regex UnitPiece = new(@"\\(?<name>[A-Za-z]+)\s*(?:\{(?<arg>[^{}]*)\})?|(?<text>[^\\]+)", RegexOptions.Compiled);

    /// <summary>
    /// A unit as text: <c>\metre\per\second\squared</c> → m/s², <c>\kilo\gram</c> → kg, <c>\celsius</c> → °C,
    /// <c>\newton\metre</c> → N m. Literal units (<c>m/s^2</c>, <c>kg.m</c>) are kept, with their powers raised.
    /// <paramref name="product"/>: what goes between two units (a narrow no-break space by default).
    /// </summary>
    public static string Units(string? units, string product = UnitProduct)
    {
        if (string.IsNullOrWhiteSpace(units)) return "";
        var sb = new StringBuilder();
        var prefix = "";           // a prefix waiting for its unit
        string? pendingPower = null; // \square, \cubic, \raiseto{n}: for the next unit
        var afterUnit = false;      // the last thing written was a unit (a product space before the next one)

        void Unit(string symbol)
        {
            if (afterUnit) sb.Append(product);
            sb.Append(prefix).Append(symbol);
            prefix = "";
            if (pendingPower is not null) { sb.Append(pendingPower); pendingPower = null; }
            afterUnit = true;
        }

        foreach (Match m in UnitPiece.Matches(units))
        {
            if (m.Groups["text"].Success)
            {
                var text = m.Groups["text"].Value;
                text = Regex.Replace(text, @"\^\s*\{?\s*([-+]?\d+)\s*\}?", p => Superscript(p.Groups[1].Value));
                text = Regex.Replace(text, @"(?<=\p{L})\.(?=\p{L})", product);
                text = text.Replace("~", " ").Replace("{", "").Replace("}", "");
                if (text.Trim().Length == 0) continue;
                sb.Append(prefix).Append(text.Trim());
                prefix = "";
                afterUnit = !text.TrimEnd().EndsWith('/');
                continue;
            }
            var name = m.Groups["name"].Value;
            var arg = m.Groups["arg"].Success ? m.Groups["arg"].Value : null;
            switch (name)
            {
                case "per":
                    sb.Append('/');
                    afterUnit = false;
                    break;
                case "squared": sb.Append('²'); break;
                case "cubed": sb.Append('³'); break;
                case "tothe" when arg is not null: sb.Append(Superscript(arg)); break;
                case "square": pendingPower = "²"; break;
                case "cubic": pendingPower = "³"; break;
                case "raiseto" when arg is not null: pendingPower = Superscript(arg); break;
                case "cdot": sb.Append('·'); afterUnit = false; break;
                default:
                    if (Prefixes.TryGetValue(name, out var pre)) { prefix += pre; break; }
                    // A unit this table doesn't know: its name, never the backslash or brackets.
                    Unit(UnitSymbols.TryGetValue(name, out var symbol) ? symbol : name);
                    if (arg is not null) sb.Append(arg);
                    break;
            }
        }
        // A prefix alone (\si{\kilo}): its symbol.
        sb.Append(prefix);
        return sb.ToString();
    }

    /// <summary>
    /// A number as siunitx prints it: <c>\pm</c> → ±, <c>\times</c> → ×, an exponent (<c>1.5e3</c>) → 1.5×10³,
    /// spaces inside it dropped (<c>9.794 \pm 0.021</c> → 9.794 ± 0.021 keeps the spaces round ±).
    /// </summary>
    public static string Number(string? number)
    {
        if (string.IsNullOrWhiteSpace(number)) return "";
        var n = number.Trim().Replace("$", "");
        n = Regex.Replace(n, @"\\pm\s*", "± ").Replace("+-", "± ");
        n = Regex.Replace(n, @"\\times\s*", "× ");
        n = Regex.Replace(n, @"(?<=\d)\s*[eE]\s*([-+]?\d+)", m => "×10" + Superscript(m.Groups[1].Value));
        n = Regex.Replace(n, @"\s*([±×])\s*", " $1 ");
        // A sign that starts the number (\num{\pm 3}) keeps no space before it.
        n = n.Replace("{", "").Replace("}", "");
        return Regex.Replace(n, @"\s+", " ").Trim();
    }

    /// <summary>
    /// A quantity: the number, then the unit, with <paramref name="space"/> between them, except before a plain angle
    /// (°, ′, ″: <c>\SI{30}{\degree}</c> → 30°), which siunitx sets without one.
    /// </summary>
    public static string Quantity(string? number, string? units, string space = "\u00A0")
    {
        var n = Number(number);
        var u = Units(units);
        if (u.Length == 0) return n;
        if (n.Length == 0) return u;
        return n + (IsAngle(u) ? "" : space) + u;
    }

    /// <summary>Whether a unit's text is a plain angle (°, ′, ″, not °C), which siunitx sets against its number.</summary>
    public static bool IsAngle(string unit) =>
        unit.Length > 0 && (unit[0] is '′' or '″' || unit[0] == '°' && !(unit.Length > 1 && char.IsLetter(unit[1])));
}

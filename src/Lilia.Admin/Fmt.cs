namespace Lilia.Admin;

/// <summary>Dates as the operator reads them: Paris time, short.</summary>
public static class Fmt
{
    private static readonly TimeZoneInfo ParisZone = TryZone("Europe/Paris");

    public static string When(DateTime utc) =>
        Paris(utc).ToString("d MMM HH:mm");

    public static string When(DateTime? utc) => utc is { } u ? When(u) : "–";

    public static string Day(DateTime utc) =>
        Paris(utc).ToString("d MMM yyyy");

    /// <summary>Paris time of day, <c>18:02</c> (the story's lines, 30 Nov 2026).</summary>
    public static string Time(DateTime utc) => Paris(utc).ToString("HH:mm");

    /// <summary>The Paris calendar day a moment falls on.</summary>
    public static DateOnly ParisDay(DateTime utc) => DateOnly.FromDateTime(Paris(utc));

    /// <summary>When a Paris day starts, as UTC (14 Dec 2026: the Activity log's "today" and "14 days" start at Paris midnight).</summary>
    public static DateTime ParisDayStartUtc(DateOnly day) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), ParisZone), DateTimeKind.Utc);

    /// <summary>How long ago, in plain words: <c>12 min ago</c>, <c>3 days ago</c>; <c>just now</c> under a minute.</summary>
    public static string Ago(DateTime utc, DateTime now) => now - utc < TimeSpan.FromMinutes(1) ? "just now" : Span(now - utc) + " ago";

    /// <summary>A long day heading: <c>Monday 30 November 2026</c>.</summary>
    public static string DayLong(DateOnly day) => day.ToString("dddd d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A span in plain words: <c>45 s</c>, <c>12 min</c>, <c>3 h</c>, <c>4 days</c>.</summary>
    /// <remarks>1 Dec 2026 (launch-bot #305): under a day, hours and minutes ("4 h 12 min"), so two times hours after
    /// sign-up keep their order; from a day, whole days.</remarks>
    public static string Span(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{Math.Max(0, (int)t.TotalSeconds)} s"
        : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min"
        : t.TotalHours < 24 ? (t.Minutes == 0 ? $"{(int)t.TotalHours} h" : $"{(int)t.TotalHours} h {t.Minutes} min")
        : Math.Round(t.TotalDays) <= 1 ? "1 day"
        : $"{(int)Math.Round(t.TotalDays)} days";

    /// <summary>A UTC moment as Paris wall-clock time (the Pulse's day-and-hour grid, 10 Dec 2026).</summary>
    public static DateTime ParisLocal(DateTime utc) => Paris(utc);

    private static DateTime Paris(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), ParisZone);

    /// <summary>
    /// A plus-address made short for a list (1 Dec 2026, launch-bot #305): the local part before the +tag cut to 8
    /// characters, the +tag and the domain kept. <c>oussama.dinia+mcp11@gmail.com</c> → <c>oussama.…+mcp11@gmail.com</c>.
    /// Any other address is left as it is.
    /// </summary>
    public static string ShortEmail(string? email)
    {
        if (string.IsNullOrEmpty(email)) return "";
        var at = email.LastIndexOf('@');
        var plus = email.IndexOf('+');
        if (at < 0 || plus < 0 || plus > at) return email;
        var head = email[..plus];
        return (head.Length > 8 ? head[..8] + "…" : head) + email[plus..];
    }

    public static string Number(long n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture).Replace(",", " ");

    private static TimeZoneInfo TryZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}

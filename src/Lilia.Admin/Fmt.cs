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

    /// <summary>A long day heading: <c>Monday 30 November 2026</c>.</summary>
    public static string DayLong(DateOnly day) => day.ToString("dddd d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A span in plain words: <c>45 s</c>, <c>12 min</c>, <c>3 h</c>, <c>4 days</c>.</summary>
    public static string Span(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{Math.Max(0, (int)t.TotalSeconds)} s"
        : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min"
        : t.TotalHours < 48 ? $"{(int)t.TotalHours} h"
        : $"{(int)Math.Round(t.TotalDays)} days";

    private static DateTime Paris(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), ParisZone);

    public static string Number(long n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture).Replace(",", " ");

    private static TimeZoneInfo TryZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }
}

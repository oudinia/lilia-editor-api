using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lilia.Api.Services.Email;

/// <param name="LogSubject">The subject as the email log may keep it (<see cref="EmailTemplates.SubjectForLog"/>).</param>
public sealed record RenderedEmail(string Subject, string Html, string Text, string? LogSubject = null);

/// <summary>
/// The emails Olivia designed on 17 Oct (design-handoffs/2026-10-17-email-design): white, ink, one blue,
/// the L mark, in en/fr/es. The generated files are embedded as they are (<c>Emails/{lang}.{key}.html|txt</c>; language first, or MSBuild reads a culture suffix)
/// and <c>subjects.json</c>); this fills their <c>{{variables}}</c> and <c>{{#if x}}…{{/if}}</c> blocks.
/// HTML values are escaped; the plain-text part gets them as they are.
/// </summary>
public static partial class EmailTemplates
{
    public static readonly string[] Languages = ["en", "fr", "es"];

    /// <summary>Where the designs point; replaced by <c>Email:BaseUrl</c> when that differs (the test copy).</summary>
    public const string DesignBaseUrl = "https://editor.liliaeditor.com";

    private static readonly ConcurrentDictionary<string, string> Files = new();
    private static readonly Lazy<JsonDocument> Subjects = new(() => JsonDocument.Parse(Read("subjects.json")));

    /// <summary>en, fr or es from a locale such as "fr-FR"; anything else is English.</summary>
    public static string Language(string? locale)
    {
        var two = (locale ?? "").Trim().ToLowerInvariant();
        two = two.Length >= 2 ? two[..2] : two;
        return Languages.Contains(two) ? two : "en";
    }

    /// <summary>A day as the emails write it: 31 October 2026, 31 octobre 2026, 31 de octubre de 2026.</summary>
    public static string Date(DateTime utc, string? locale) => Language(locale) switch
    {
        "fr" => utc.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR")),
        "es" => utc.ToString("d 'de' MMMM 'de' yyyy", CultureInfo.GetCultureInfo("es-ES")),
        _ => utc.ToString("d MMMM yyyy", CultureInfo.InvariantCulture),
    };

    public static bool Exists(string key) =>
        typeof(EmailTemplates).Assembly.GetManifestResourceNames().Contains($"Emails.en.{key}.html");

    public static RenderedEmail Render(string key, string? locale, IReadOnlyDictionary<string, string?> values, string? baseUrl = null)
    {
        var lang = Language(locale);
        // Subjects take the same {{variables}} (the two-step code puts the code in it, 25 Oct).
        var subject = Fill(Subjects.Value.RootElement.GetProperty(key).GetProperty(lang).GetProperty("subject").GetString()!, values, encode: false);
        var html = Fill(Read($"{lang}.{key}.html"), values, encode: true);
        var text = Fill(Read($"{lang}.{key}.txt"), values, encode: false);
        var origin = (baseUrl ?? DesignBaseUrl).TrimEnd('/');
        if (origin != DesignBaseUrl)
        {
            html = html.Replace(DesignBaseUrl, origin);
            text = text.Replace(DesignBaseUrl, origin);
        }
        return new RenderedEmail(subject, html, text, SubjectForLog(key, lang, values));
    }

    /// <summary>The values a logged subject may show (3 Dec 2026): a number of credits, who shared or invited.</summary>
    public static readonly IReadOnlySet<string> LoggableSubjectValues = new HashSet<string>(StringComparer.Ordinal) { "credits", "actor_name" };

    /// <summary>
    /// The subject for the email log (3 Dec 2026): the template's subject with only <see cref="LoggableSubjectValues"/>
    /// filled in; every other value stays a placeholder, <c>[doc_title]</c>, <c>[code]</c>, <c>[team_name]</c>, so a
    /// two-step code, a document's title or a team's name is never stored.
    /// </summary>
    public static string SubjectForLog(string key, string? locale, IReadOnlyDictionary<string, string?> values)
    {
        var template = Subjects.Value.RootElement.GetProperty(key).GetProperty(Language(locale)).GetProperty("subject").GetString()!;
        var safe = values.Where(kv => LoggableSubjectValues.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var placeholders = Variable().Replace(template, m => LoggableSubjectValues.Contains(m.Groups[1].Value) ? m.Value : $"[{m.Groups[1].Value}]");
        return Fill(placeholders, safe, encode: false);
    }

    public static string Fill(string template, IReadOnlyDictionary<string, string?> values, bool encode)
    {
        string? Value(string name) => values.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        var s = IfBlock().Replace(template, m => Value(m.Groups[1].Value) is null ? "" : m.Groups[2].Value);
        // "Welcome to Lilia, {{first_name}}" reads "Welcome to Lilia", "Hi {{first_name}}, you" "Hi, you".
        if (Value("first_name") is null) s = s.Replace(", {{first_name}}", "").Replace(" {{first_name}},", ",");
        // The publisher line waits on the owner's details (LEGAL-6): no empty paragraph meanwhile.
        if (Value("publisher_line") is null)
        {
            s = EmptyPublisherParagraph().Replace(s, "");
            s = s.Replace("\n{{publisher_line}}", "");
        }
        return Variable().Replace(s, m =>
        {
            var v = Value(m.Groups[1].Value) ?? "";
            return encode ? WebUtility.HtmlEncode(v) : v;
        });
    }

    private static string Read(string name) => Files.GetOrAdd(name, n =>
    {
        using var stream = typeof(EmailTemplates).Assembly.GetManifestResourceStream($"Emails.{n}")
            ?? throw new InvalidOperationException($"Email template Emails.{n} is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    [GeneratedRegex(@"\{\{#if ([a-z_]+)\}\}(.*?)\{\{/if\}\}", RegexOptions.Singleline)]
    private static partial Regex IfBlock();

    [GeneratedRegex(@"\{\{([a-z_]+)\}\}")]
    private static partial Regex Variable();

    [GeneratedRegex(@"<p[^>]*>\{\{publisher_line\}\}</p>")]
    private static partial Regex EmptyPublisherParagraph();
}

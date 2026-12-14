namespace Lilia.Admin.Components.Activity;

/// <summary>
/// The Activity log's addresses (14 Dec 2026, the owner: "Separate pages per category better."): one page per kind, and
/// every link keeps the test-accounts switch (<c>test=1</c>) so moving between tabs never drops it.
/// </summary>
public static class ActivityLinks
{
    public const string Actions = "activity-log";
    public const string Connections = "activity-log/connections";
    public const string People = "activity-log/people";

    /// <summary><paramref name="path"/> with the switch and any other query parts; empty parts are left out.</summary>
    public static string With(string path, bool test, params string?[] query)
    {
        var parts = query.Where(q => !string.IsNullOrEmpty(q)).Cast<string>().ToList();
        if (test) parts.Add("test=1");
        return parts.Count == 0 ? path : path + "?" + string.Join("&", parts);
    }

    public static string Person(string userId, bool test) => With("activity-log/" + Uri.EscapeDataString(userId), test);

    public static string PersonConnections(string userId, bool test) =>
        With("activity-log/" + Uri.EscapeDataString(userId) + "/connections", test);

    /// <summary>The Activity log's own tabs, in order: key, label, address.</summary>
    public static IReadOnlyList<ActivityTab> Main(bool test) =>
    [
        new("actions", "Actions", With(Actions, test)),
        new("connections", "Connections", With(Connections, test)),
        new("people", "People", With(People, test)),
    ];

    /// <summary>A person's two tabs: what they did, and their app's connections.</summary>
    public static IReadOnlyList<ActivityTab> PersonTabs(string userId, bool test, int? did = null, int? connections = null) =>
    [
        new("did", did is { } d ? $"What they did ({d})" : "What they did", Person(userId, test)),
        new("connections", connections is { } c ? $"Connections ({c})" : "Connections", PersonConnections(userId, test)),
    ];
}

public sealed record ActivityTab(string Key, string Label, string Href);

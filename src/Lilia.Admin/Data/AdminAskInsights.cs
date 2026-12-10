using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>A label and how many times it came (a topic, a model).</summary>
public sealed record AskCount(string Label, int Count);

/// <summary>
/// One question to Ask Lilia, without its words: when, how long it was (a word count, counted inside the database),
/// how many files came with it, the topic and model of the answer, and whether the answer changed the document.
/// </summary>
public sealed record AskQuestion(DateTime At, Guid ConversationId, Guid? DocumentId, int Words, int Files, string Topic, string? Model,
    bool Answered, bool Changed);

/// <summary>One call an app (Claude, ChatGPT) made to Lilia's connector: the tool, how it went, the app and the document.</summary>
public sealed record AppCall(DateTime At, string Tool, bool Ok, string App, Guid? DocumentId, int? Ms);

/// <summary>
/// What a person did with Lilia through apps (the MCP connector) over the window, from their steps: tool calls by tool,
/// failures, apps, the Lilia prompts they opened, documents touched. Tool and prompt names only: what the person typed in
/// the app never reaches Lilia, and a call's arguments are never recorded.
/// </summary>
public sealed record AppInsights(int Calls, int Failed, int Visits, int Documents, int? MedianMs,
    IReadOnlyList<AskCount> Tools, IReadOnlyList<AskCount> Apps, IReadOnlyList<AskCount> Prompts, IReadOnlyList<AppCall> Recent,
    DateTime? Last, IReadOnlyList<AskCount>? FailedTools = null);

/// <summary>What a person asked Ask Lilia over the window, as facts about the questions, never their text.</summary>
/// <param name="Requests">Every call to the AI (the chat, the outline drafts, the inline tools), from the request log.</param>
/// <param name="MedianSeconds">The median time to an answer, over the requests that recorded it.</param>
public sealed record AskInsights(int Days, int Questions, int Conversations, int Changed, int WithFiles, int Credits,
    int? MedianWords, int Short, int Medium, int Long,
    int Requests, int Failed, int Unfinished, double? MedianSeconds,
    IReadOnlyList<AskCount> Topics, IReadOnlyList<AskCount> Models, IReadOnlyList<AskQuestion> Recent,
    DateTime? Last, int Busiest = -1, AppInsights? Apps = null);

/// <summary>
/// Prompt insights for a person's story (10 Dec 2026, the owner: "insight on the prompts … without GDPR issues").
/// What a person asks Lilia, told without the words they wrote: the topic Ask Lilia routed the question to, how long the
/// question was, files attached, the model, whether the answer changed the document, failures and speed. The word count
/// and the file count are computed by the database, so a question's text never reaches the admin console; a
/// conversation's title is never read either.
/// </summary>
public sealed class AdminAskInsights(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock)
{
    public const int ShortUpTo = 10;
    public const int LongFrom = 61;
    public const int RecentShown = 25;
    /// <summary>A request still "pending" this long after it started never finished (closed tab, crash).</summary>
    public static readonly TimeSpan PendingGivesUp = TimeSpan.FromMinutes(10);

    public async Task<AskInsights> LoadAsync(string userId, int days = 30, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 365);
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-days);

        // Facts only: the reply is the next message of the same conversation when it isn't another question.
        var rows = await db.Database.SqlQuery<QuestionRow>($"""
            select q.created_at as "At", q.conversation_id as "ConversationId", c.document_id as "DocumentId",
                   coalesce(array_length(regexp_split_to_array(nullif(btrim(q.content->>'text'), ''), '\s+'), 1), 0) as "Words",
                   case when jsonb_typeof(q.content->'files') = 'array' then jsonb_array_length(q.content->'files') else 0 end as "Files",
                   case when r.role <> 'user' then r.content->>'skillName' end as "Skill",
                   case when r.role <> 'user' then r.content->>'model' end as "Model",
                   coalesce(r.role <> 'user', false) as "Answered",
                   coalesce(r.role <> 'user' and (r.content->>'undoVersionId' is not null
                       or (jsonb_typeof(r.content->'commands') = 'array' and jsonb_array_length(r.content->'commands') > 0)), false) as "Changed"
            from ai_messages q
            join ai_conversations c on c.id = q.conversation_id
            left join lateral (select m.role, m.content from ai_messages m
                               where m.conversation_id = q.conversation_id and m.sort_order > q.sort_order
                               order by m.sort_order limit 1) r on true
            where c.owner_id = {userId} and q.role = 'user' and q.created_at >= {since}
            order by q.created_at desc
            limit 2000
            """).ToListAsync(ct);

        var questions = rows.Select(r => new AskQuestion(DateTime.SpecifyKind(r.At, DateTimeKind.Utc), r.ConversationId, r.DocumentId,
            r.Words, r.Files, Topic(r.Skill, r.Answered), ModelName(r.Model), r.Answered, r.Changed)).ToList();

        var requests = await db.AiRequests.AsNoTracking().Where(r => r.UserId == userId && r.CreatedAt >= since)
            .Select(r => new { r.CreatedAt, r.Status, r.LatencyMs, r.Model }).ToListAsync(ct);
        var credits = await db.AiCreditLedger.AsNoTracking()
            .Where(l => l.UserId == userId && l.CreatedAt >= since && l.Delta < 0 && (l.Reason == "spend" || l.Reason == "pack"))
            .SumAsync(l => (int?)-l.Delta, ct) ?? 0;

        var words = questions.Select(q => q.Words).Where(w => w > 0).Order().ToList();
        var latencies = requests.Where(r => r.Status == "success" && r.LatencyMs is > 0).Select(r => r.LatencyMs!.Value).Order().ToList();

        // Topics: the skill each answer was routed to (the reply names it).
        var topics = questions.GroupBy(q => q.Topic).Select(g => new AskCount(g.Key, g.Count())).OrderByDescending(c => c.Count).ThenBy(c => c.Label).ToList();
        var models = requests.GroupBy(r => ModelName(r.Model) ?? "Unknown").Select(g => new AskCount(g.Key, g.Count()))
            .OrderByDescending(c => c.Count).ToList();
        var busiest = questions.Count == 0 ? -1
            : questions.GroupBy(q => Fmt.ParisLocal(q.At).Hour).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;

        return new AskInsights(days, questions.Count, questions.Select(q => q.ConversationId).Distinct().Count(),
            questions.Count(q => q.Changed), questions.Count(q => q.Files > 0), credits,
            words.Count == 0 ? null : (int)Math.Round((words[(words.Count - 1) / 2] + words[words.Count / 2]) / 2.0, MidpointRounding.AwayFromZero),
            questions.Count(q => q.Words is > 0 and <= ShortUpTo), questions.Count(q => q.Words is > ShortUpTo and < LongFrom),
            questions.Count(q => q.Words >= LongFrom),
            requests.Count, requests.Count(r => r.Status is "error" or "rate_limited"),
            requests.Count(r => r.Status == "pending" && now - r.CreatedAt > PendingGivesUp),
            latencies.Count == 0 ? null : Math.Round(latencies[(latencies.Count - 1) / 2] / 1000.0, 1),
            topics, models, questions.Take(RecentShown).ToList(),
            questions.Count > 0 ? questions[0].At : requests.Count > 0 ? requests.Max(r => r.CreatedAt) : null, busiest,
            await AppsAsync(db, userId, since, ct));
    }

    public const int AppCallsShown = 20;

    /// <summary>The connector's side, from the person's steps (kept 30 days): tool calls, apps, prompts opened.</summary>
    private static async Task<AppInsights> AppsAsync(LiliaDbContext db, string userId, DateTime since, CancellationToken ct)
    {
        string[] kinds = ["connector.call", "connector.prompt", "connector.connected", "session.start"];
        var steps = await db.UserSteps.AsNoTracking()
            .Where(s => s.UserId == userId && s.At >= since && s.Source == "connector" && kinds.Contains(s.Kind))
            .OrderByDescending(s => s.At).Take(5000)
            .Select(s => new { s.At, s.Kind, s.Detail, s.SessionId, s.DurationMs, s.DocumentId }).ToListAsync(ct);
        // The app each visit came through, from its first step naming it (as the story does).
        var apps = steps.Where(s => s.SessionId != null && s.Kind is "session.start" or "connector.connected" && !string.IsNullOrWhiteSpace(s.Detail))
            .OrderBy(s => s.At).GroupBy(s => s.SessionId!).ToDictionary(g => g.Key, g => StoryText.AppName(g.First().Detail));
        string AppOf(string? session) => session is not null && apps.TryGetValue(session, out var a) && a is { Length: > 0 } and not "app" ? a : "Unnamed app";

        var calls = steps.Where(s => s.Kind == "connector.call").Select(s =>
        {
            var parts = (s.Detail ?? "").Split(": ", 2);
            return new AppCall(DateTime.SpecifyKind(s.At, DateTimeKind.Utc), parts[0].Length > 0 ? parts[0] : "unknown",
                parts.Length < 2 || parts[1] == "ok", AppOf(s.SessionId), s.DocumentId, s.DurationMs);
        }).ToList();
        var prompts = steps.Where(s => s.Kind == "connector.prompt")
            .GroupBy(s => StoryText.PromptTitle((s.Detail ?? "").Split(": ")[0])).Select(g => new AskCount(g.Key, g.Count()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Label).ToList();
        var ms = calls.Where(c => c.Ms is > 0).Select(c => c.Ms!.Value).Order().ToList();

        static List<AskCount> Count(IEnumerable<string> labels) => labels.GroupBy(l => l).Select(g => new AskCount(g.Key, g.Count()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Label).ToList();
        return new AppInsights(calls.Count, calls.Count(c => !c.Ok),
            // Every visit through an app, with or without a tool call (10 Dec 2026: "connected, loaded 36 tools, no call yet" read as "nothing yet").
            steps.Where(s => s.SessionId != null).Select(s => s.SessionId).Distinct().Count(),
            calls.Where(c => c.DocumentId != null).Select(c => c.DocumentId).Distinct().Count(),
            ms.Count == 0 ? null : ms[(ms.Count - 1) / 2],
            Count(calls.Select(c => c.Tool)), Count(calls.Select(c => c.App)), prompts, calls.Take(AppCallsShown).ToList(),
            steps.Where(s => s.Kind is "connector.call" or "connector.prompt").Select(s => (DateTime?)s.At).FirstOrDefault(),
            Count(calls.Where(c => !c.Ok).Select(c => c.Tool)));
    }

    /// <summary>Ask Lilia's skill names in plain words (the reply's <c>skillName</c>).</summary>
    internal static string Topic(string? skill, bool answered) => skill switch
    {
        _ when !answered => "No answer",
        "Document Architect" => "Outline and drafting",
        "Equation" => "Equations",
        "Polish" => "Polishing the wording",
        "Figure" => "Figures",
        "Tutor" => "How to use Lilia",
        "Coverage" => "Can Lilia compile this?",
        "Journal" => "Journal or venue format",
        "Table" => "Tables",
        "Citations" => "Citations",
        "Compile Doctor" => "Fixing a compile error",
        "Tools" => "Quick conversions",
        "Review" => "Review of the document",
        "Challenge" => "Challenge (jury, reviewer)",
        null or "" => "General question",
        _ => skill,
    };

    /// <summary>"claude-haiku-5-5" → "Haiku 5.5", "claude-sonnet-5" → "Sonnet 5"; anything else as it is.</summary>
    internal static string? ModelName(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var parts = id.Split('-');
        if (parts.Length < 3 || parts[0] != "claude") return id;
        var family = char.ToUpperInvariant(parts[1][0]) + parts[1][1..];
        var version = string.Join(".", parts.Skip(2).TakeWhile(p => p.Length <= 2 && p.All(char.IsDigit)));
        return version.Length == 0 ? family : $"{family} {version}";
    }

    /// <summary>A question row as the query returns it (property names match the column aliases).</summary>
    public sealed class QuestionRow
    {
        public DateTime At { get; set; }
        public Guid ConversationId { get; set; }
        public Guid? DocumentId { get; set; }
        public int Words { get; set; }
        public int Files { get; set; }
        public string? Skill { get; set; }
        public string? Model { get; set; }
        public bool Answered { get; set; }
        public bool Changed { get; set; }
    }
}

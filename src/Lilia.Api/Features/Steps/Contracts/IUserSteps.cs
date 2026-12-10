namespace Lilia.Api.Features.Steps.Contracts;

/// <summary>
/// Records a step of a person's journey (30 Nov 2026; <see cref="Lilia.Core.Entities.UserStep"/>). Never blocks and
/// never throws: the step goes on a bounded queue that a background writer empties, and is dropped (and counted) when
/// the queue is full. Called by the request capture and, for what no route says, by the code that knows:
/// the account's creation, the address confirmed, a connector call.
/// </summary>
public interface IUserSteps
{
    void Record(StepEntry entry);

    /// <summary>Steps dropped because the queue was full, since start.</summary>
    long Dropped { get; }
}

/// <summary>
/// One step to record. <paramref name="Source"/> and <paramref name="SessionId"/> come from the current request when
/// left out (or <c>server</c> outside one). <paramref name="OnlyIfFirst"/>: written only when the person has no step
/// of this kind with this detail yet (a connector connected). <paramref name="DocumentId"/>: the document the step was
/// about (10 Dec 2026, the admin's Pulse), its id only.
/// </summary>
public sealed record StepEntry(
    string UserId,
    string Kind,
    string? Route = null,
    int? Status = null,
    int? DurationMs = null,
    string? Detail = null,
    string? Source = null,
    string? SessionId = null,
    bool OnlyIfFirst = false,
    Guid? DocumentId = null);

/// <summary>The step kinds: short codes the admin's story reads.</summary>
public static class StepKinds
{
    public const string AccountCreated = "account.created";
    public const string SessionStart = "session.start";
    public const string EmailConfirmed = "email.confirmed";
    public const string Entry = "entry";
    public const string DocumentCreate = "document.create";
    public const string DocumentOpen = "document.open";
    public const string EditorEdit = "editor.edit";
    public const string Import = "import";
    public const string Export = "export";
    public const string Compile = "compile";
    public const string Ask = "ask";
    public const string ConnectorCall = "connector.call";
    public const string ConnectorConnected = "connector.connected";
    /// <summary>An app loaded the tool list (once per visit): the client's name, the tool count, the answer's size (1 Dec 2026).</summary>
    public const string ConnectorToolsListed = "connector.tools_listed";
    /// <summary>An app loaded the prompt list (once per visit).</summary>
    public const string ConnectorPromptsListed = "connector.prompts_listed";
    /// <summary>An app opened one of Lilia's prompts ("write_paper: ok"): the prompt's name only, never its arguments (10 Dec 2026).</summary>
    public const string ConnectorPrompt = "connector.prompt";
    public const string Error = "error";

    /// <summary>Once in an account's life: kept 90 days like errors, not 30 (the funnel reads them).</summary>
    public static readonly string[] Milestones = [AccountCreated, EmailConfirmed, ConnectorConnected, Entry];
}

public static class StepSources
{
    public const string Web = "web";
    public const string Connector = "connector";
    public const string Server = "server";
}

public static class UserStepsExtensions
{
    /// <summary>A step not tied to a route: the account created, the address confirmed.</summary>
    public static void Record(this IUserSteps steps, string userId, string kind, string? detail = null) =>
        steps.Record(new StepEntry(userId, kind, Detail: detail));
}

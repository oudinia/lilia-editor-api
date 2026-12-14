namespace Lilia.Api.Features.Steps.Contracts;

/// <summary>
/// How an MCP call ended when an inner filter knows better than the reply's error flag: the daily or monthly allowance
/// refused it (<c>limit</c>; 14 Dec 2026, the [Activity] lines). Carried down the call by an <see cref="AsyncLocal{T}"/>
/// box the outer filter (<c>McpActivity</c>) opens. A contract, so the connector's allowance (outside the slice) may mark it.
/// </summary>
public static class ActivityOutcome
{
    private static readonly AsyncLocal<Box?> Current = new();

    public sealed class Box
    {
        public string? Result { get; set; }
    }

    /// <summary>Opens the box for one call; <see cref="Mark"/> fills it.</summary>
    public static Box Open() => Current.Value = new Box();

    /// <summary>Says how the current call ended (<c>limit</c>, <c>refused</c>). Nothing happens outside an opened call.</summary>
    public static void Mark(string result)
    {
        if (Current.Value is { } box) box.Result = result;
    }
}

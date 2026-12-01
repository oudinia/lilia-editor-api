using Microsoft.Extensions.AI;

namespace Lilia.Api.Services;

/// <summary>
/// What a run of model calls has used so far (1 Dec 2026, the owner: "everything charged to our Anthropic API key must
/// be measured, from every path"). The maths and figure runners add each call's usage here as it comes back, so a turn
/// that fails after a paid call (a TeX check that throws, a second call that times out) still records what Anthropic
/// billed. Before, their audit row kept 0 tokens and no cost on failure, and the cache tokens were never read.
/// </summary>
public sealed class AiCallTally
{
    public AiTokenUse Use { get; private set; } = AiTokenUse.None;

    /// <summary>Model calls made.</summary>
    public int Calls { get; private set; }

    /// <summary>The largest single call's input.</summary>
    public int LargestPrompt { get; private set; }

    public void Add(UsageDetails? usage)
    {
        var use = AiUsage.From(usage);
        Use += use;
        Calls++;
        LargestPrompt = Math.Max(LargestPrompt, use.Input);
    }

    /// <summary>At Anthropic's list prices, the prompt cache priced in.</summary>
    public decimal CostUsd(string model) => AiArchitectPricing.ComputeCostUsd(model, Use);
}

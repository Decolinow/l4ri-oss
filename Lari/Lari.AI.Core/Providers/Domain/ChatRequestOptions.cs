namespace Lari.AI.Core.Providers.Domain;

/// <summary>Keys of <c>ChatOptions.AdditionalProperties</c> that every Lari chat adapter which supports the setting honours.</summary>
public static class ChatRequestOptions
{
    /// <summary>
    /// A boolean that, when false, asks the adapter not to write the request into the provider's prompt cache, for a one-off call
    /// whose prefix no later request repeats.
    /// </summary>
    public const string PromptCaching = "lari.prompt_caching";

    /// <summary>The token budget (<see cref="long"/> or <see cref="int"/>) of the whole agentic turn, told to a model that accepts one. Advisory: nothing stops at it.</summary>
    public const string TaskBudgetTokens = "lari.task_budget_tokens";

    /// <summary>What is left of <see cref="TaskBudgetTokens"/>, sent only after the history was compacted (the provider can no longer count the spend itself).</summary>
    public const string TaskBudgetRemaining = "lari.task_budget_remaining";

    /// <summary>The id of a stronger model the answering one may consult in the middle of the turn; ignored by an adapter or model pair that cannot.</summary>
    public const string AdvisorModel = "lari.advisor_model";

    /// <summary>The most consultations of <see cref="AdvisorModel"/> in one turn.</summary>
    public const string AdvisorMaxUses = "lari.advisor_max_uses";

    /// <summary>The consultations of a run that asks for an advisor without saying how many.</summary>
    public const int AdvisorDefaultMaxUses = 10;

    /// <summary>The most output tokens (thinking included) of one consultation, so its cost has a ceiling.</summary>
    public const int AdvisorMaxOutputTokens = 2048;
}

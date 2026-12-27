using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Application;

// The language an agent answers a person in, and the check of it that only observes.
public sealed partial class InMemoryAgentRuntime
{
    /// <summary>
    /// The language of a run that answers a person in a conversation: the one they picked, else the agent's, else Portuguese. Null
    /// for a delegated run, a run outside a conversation, one with a response schema, and a host with no preferences and no
    /// language on the agent.
    /// </summary>
    private async ValueTask<string?> ResolveReplyLanguageAsync(
        AgentDefinition agent, AgentRunRequest request, string tenantId, string userId, Guid? sessionId,
        CancellationToken cancellationToken)
    {
        if (request.ParentRunId is not null || sessionId is null || agent.ResponseSchema is not null
            || (_userPreferences is null && agent.ReplyLanguage is null))
        {
            return null;
        }

        try
        {
            var stored = _userPreferences is null ? null : await _userPreferences.GetAsync(tenantId, userId, cancellationToken);
            if (stored?.Values.GetValueOrDefault(UserPreferencesPolicy.LanguageKey) is { } picked)
            {
                return picked;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "The language preference could not be read; the agent's language is used.");
        }

        return agent.ReplyLanguage ?? AgentReplyLanguages.Default;
    }

    private static string ReplyLanguageInstruction(string language)
        => language.StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? "Answer in English, unless the person asks for another language."
            : "Responda em português do Brasil, a menos que a pessoa peça outro idioma.";

    // Observe only: a reply in another language is logged, never held back or rewritten.
    private void ObserveReplyLanguage(string? language, string output, AgentRunId runId, string agentName)
    {
        if (language is null || string.IsNullOrWhiteSpace(output))
        {
            return;
        }

        var matches = language.StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? EvalText.AnswersInEnglish(output)
            : EvalText.AnswersInPortuguese(output);
        if (!matches)
        {
            _logger?.LogInformation(
                "reply_language.mismatch: RunId={RunId} Agent={AgentName} Expected={Language}.", runId.Value, agentName, language);
        }
    }
}

using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.AI;
using System.Text;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// HyDE (Hypothetical Document Embeddings) query expander.
/// Uses a chat model to generate hypothetical answer passages for a query,
/// which are then used to improve retrieval recall by expanding the search space.
/// </summary>
public sealed class HydeQueryExpander : IQueryExpander
{
    private readonly IChatClient _chatClient;
    private readonly IModelCallUsageRecorder? _usageRecorder;

    /// <inheritdoc />
    public string Name => "HydeQueryExpander";

    /// <summary>Creates the expander over the chat client; the usage recorder is optional.</summary>
    public HydeQueryExpander(IChatClient chatClient, IModelCallUsageRecorder? usageRecorder = null)
    {
        _chatClient = chatClient;
        _usageRecorder = usageRecorder;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ExpandAsync(
        string query,
        int count = 3,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var expandedQueries = new List<string> { query };

        // Generate hypothetical answers
        var prompt = BuildHydePrompt(query, count);
        // A used-up budget blocks the call before it is made (the recorder logs the reason); the query is then searched as typed.
        IAsyncDisposable hold;
        try
        {
            hold = await SupportingModelCalls.BeginAsync(
                _usageRecorder, EmbeddingUsagePurpose.QueryExpansion, SupportingModelCalls.Estimate(prompt, 512), cancellationToken);
        }
        catch (SupportingCallBlockedException)
        {
            return expandedQueries;
        }

        ChatResponse response;
        await using (hold)
        {
            response = await _chatClient.GetResponseAsync(
                prompt,
                cancellationToken: cancellationToken);
            await SupportingModelCalls.ReportAsync(
                _usageRecorder, EmbeddingUsagePurpose.QueryExpansion, _chatClient, response, cancellationToken);
        }

        var hypotheticalAnswers = ParseHypotheticalAnswers(response.Text, count);
        expandedQueries.AddRange(hypotheticalAnswers);

        return expandedQueries;
    }

    private static string BuildHydePrompt(string query, int count)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Generate {count} hypothetical answers to the following question. ");
        sb.AppendLine("Each answer should be a complete, plausible response that might be found in a document.");
        sb.AppendLine("Format each answer on a new line, prefixed with 'Answer N:' where N is the answer number.");
        sb.AppendLine();
        sb.AppendLine($"Question: {query}");
        sb.AppendLine();
        sb.AppendLine("Answers:");
        return sb.ToString();
    }

    private static IReadOnlyList<string> ParseHypotheticalAnswers(string response, int expectedCount)
    {
        var answers = new List<string>();
        var lines = response.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            // Look for lines starting with "Answer N:" pattern
            if (trimmed.StartsWith("Answer", StringComparison.OrdinalIgnoreCase))
            {
                var colonIndex = trimmed.IndexOf(':');
                if (colonIndex > 0 && colonIndex < trimmed.Length - 1)
                {
                    var answer = trimmed[(colonIndex + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(answer))
                    {
                        answers.Add(answer);
                    }
                }
            }
            // Also accept lines that don't match the pattern but contain content
            else if (trimmed.Length > 20 && !trimmed.StartsWith("Question", StringComparison.OrdinalIgnoreCase))
            {
                answers.Add(trimmed);
            }
        }

        // Return up to expectedCount answers
        return answers.Take(expectedCount).ToList();
    }
}

using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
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
    private readonly IChatClient? _chatClient;
    private readonly IDefaultAgentProviderResolver? _defaultProvider;
    private readonly IChatClientProvider? _chatClients;
    private readonly IModelCallUsageRecorder? _usageRecorder;

    /// <inheritdoc />
    public string Name => "HydeQueryExpander";

    /// <summary>Creates the expander over the chat client; the usage recorder is optional.</summary>
    public HydeQueryExpander(IChatClient chatClient, IModelCallUsageRecorder? usageRecorder = null)
    {
        _chatClient = chatClient;
        _usageRecorder = usageRecorder;
    }

    /// <summary>
    /// Creates the expander that asks, for each search, the chat model of the tenant the search runs for, and
    /// <paramref name="chatClient"/> outside a tenant or when the tenant has none.
    /// </summary>
    public HydeQueryExpander(IChatClient chatClient, IChatClientProvider chatClients, IModelCallUsageRecorder? usageRecorder = null)
        : this(chatClient, usageRecorder)
    {
        _chatClients = chatClients;
    }

    // For a host that pins no default client: each search asks the tenant's default provider.
    internal HydeQueryExpander(IChatClientProvider chatClients, IDefaultAgentProviderResolver defaultProvider, IModelCallUsageRecorder? usageRecorder)
    {
        _chatClients = chatClients;
        _defaultProvider = defaultProvider;
        _usageRecorder = usageRecorder;
    }

    private async ValueTask<IChatClient?> ResolveClientAsync(CancellationToken cancellationToken)
    {
        if (_chatClients is null || ModelCallUsageScope.Current?.TenantId is not { Length: > 0 } tenantId)
        {
            return _chatClient;
        }

        try
        {
            var client = await _chatClients.GetClientAsync(null, tenantId, cancellationToken) ?? _chatClient;
            if (client is null && _defaultProvider is not null
                && await _defaultProvider.ResolveAsync(tenantId, cancellationToken) is { } resolution)
            {
                client = await _chatClients.GetClientAsync(resolution.Provider, tenantId, cancellationToken);
            }

            return client;
        }
        catch (ModuleNotEnabledException)
        {
            return _chatClient;
        }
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
        var chatClient = await ResolveClientAsync(cancellationToken);
        if (chatClient is null)
        {
            return expandedQueries;
        }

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
            response = await chatClient.GetResponseAsync(
                prompt,
                cancellationToken: cancellationToken);
            await SupportingModelCalls.ReportAsync(
                _usageRecorder, EmbeddingUsagePurpose.QueryExpansion, chatClient, response, cancellationToken, inputCharacters: prompt.Length);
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

    private static readonly string[] PreamblePrefixes =
    [
        "here are", "here is", "here's", "sure", "certainly", "of course", "okay", "ok,", "below are", "below is", "question"
    ];

    /// <summary>
    /// The labelled answers ("Answer N: ..."), each with the unlabelled lines that continue it. A reply with no label at all falls
    /// back to its content lines, minus a lead-in sentence ("Here are three answers:") that would be searched as if it were an answer.
    /// </summary>
    internal static IReadOnlyList<string> ParseHypotheticalAnswers(string response, int expectedCount)
    {
        var labelled = new List<StringBuilder>();
        var loose = new List<string>();

        foreach (var line in response.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim().TrimStart('*', '#', '-', ' ');
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("Answer", StringComparison.OrdinalIgnoreCase) && IsLabel(trimmed, out var rest))
            {
                if (!string.IsNullOrWhiteSpace(rest))
                {
                    labelled.Add(new StringBuilder(rest));
                }

                continue;
            }

            if (labelled.Count > 0)
            {
                // A line after a label continues that answer; text before the first label is a lead-in and is dropped.
                labelled[^1].Append(' ').Append(trimmed);
            }
            else if (trimmed.Length > 20
                && !trimmed.EndsWith(':')
                && !PreamblePrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                loose.Add(trimmed);
            }
        }

        var answers = labelled.Count > 0 ? labelled.Select(builder => builder.ToString().Trim()).ToList() : loose;
        return answers.Take(expectedCount).ToList();
    }

    private static bool IsLabel(string line, out string rest)
    {
        rest = string.Empty;
        var colon = line.IndexOf(':');
        if (colon <= "Answer".Length - 1 || colon > 12)
        {
            return false;
        }

        var between = line["Answer".Length..colon].Trim().Trim('*', ' ');
        if (between.Length > 0 && !between.All(char.IsDigit))
        {
            return false;
        }

        rest = line[(colon + 1)..].Trim().Trim('*').Trim();
        return true;
    }
}

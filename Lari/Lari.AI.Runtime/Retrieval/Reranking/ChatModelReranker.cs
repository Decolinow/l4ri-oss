using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Text;

namespace Lari.AI.Runtime.Retrieval.Reranking;

/// <summary>A reranker that asks a chat model to order the results.</summary>
public sealed class ChatModelReranker : IReranker
{
    private readonly IChatClient _chatClient;
    private readonly ILogger<ChatModelReranker>? _logger;
    private readonly IModelCallUsageRecorder? _usageRecorder;

    /// <inheritdoc />
    public string Name => "ChatModelReranker";

    /// <summary>Creates the reranker over the chat client; the logger and usage recorder are optional.</summary>
    public ChatModelReranker(
        IChatClient chatClient,
        ILogger<ChatModelReranker>? logger = null,
        IModelCallUsageRecorder? usageRecorder = null)
    {
        _chatClient = chatClient;
        _logger = logger;
        _usageRecorder = usageRecorder;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RankedResult>> RerankAsync(
        string query,
        IReadOnlyList<RankedResult> candidates,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0) return Array.Empty<RankedResult>();

        var prompt = BuildRerankPrompt(query, candidates);
        // A used-up budget blocks the call before it is made (the recorder logs the reason): the candidates keep their order.
        IAsyncDisposable hold;
        try
        {
            hold = await SupportingModelCalls.BeginAsync(
                _usageRecorder, EmbeddingUsagePurpose.Reranking, SupportingModelCalls.Estimate(prompt, 64), cancellationToken);
        }
        catch (SupportingCallBlockedException)
        {
            return candidates;
        }

        ChatResponse response;
        await using (hold)
        {
            response = await _chatClient.GetResponseAsync(prompt, cancellationToken: cancellationToken);
            await SupportingModelCalls.ReportAsync(
                _usageRecorder, EmbeddingUsagePurpose.Reranking, _chatClient, response, cancellationToken);
        }

        var ranking = ParseRanking(response.Text, candidates.Count, _logger);

        var reranked = ranking
            .Select(idx => idx >= 0 && idx < candidates.Count ? candidates[idx] : null)
            .Where(r => r != null)
            .Select((r, i) => new RankedResult(r!.Id, r.Content, 1.0 - (double)i / candidates.Count, Name, r.Metadata))
            .ToArray();

        return reranked;
    }

    private static string BuildRerankPrompt(string query, IReadOnlyList<RankedResult> candidates)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are a relevance ranker. Given a query and candidate text passages, rank them by relevance.");
        sb.AppendLine("Return only the 0-indexed positions in order of relevance, comma-separated.");
        sb.AppendLine();
        sb.AppendLine($"Query: {query}");
        sb.AppendLine();
        sb.AppendLine("Candidates:");
        for (int i = 0; i < candidates.Count; i++)
        {
            sb.AppendLine($"[{i}] {Excerpt(candidates[i].Content)}");
        }
        sb.AppendLine();
        sb.Append("Ranking (e.g. 2,0,3,1): ");
        return sb.ToString();
    }

    /// <summary>The first 200 characters of a passage, never cutting a surrogate pair (an emoji or a rare script character) in half.</summary>
    internal static string Excerpt(string? content)
    {
        if (string.IsNullOrEmpty(content) || content.Length <= ExcerptLength)
        {
            return content ?? string.Empty;
        }

        var length = char.IsHighSurrogate(content[ExcerptLength - 1]) ? ExcerptLength - 1 : ExcerptLength;
        return content[..length];
    }

    private const int ExcerptLength = 200;

    // Separators a model may put between the numbers: commas, spaces, new lines, semicolons and the brackets of "[2, 0, 1]".
    private static readonly char[] RankingSeparators = [',', ' ', '\n', '\r', '\t', ';', '[', ']', '(', ')'];

    // the previous implementation neither deduped
    // nor logged malformed responses. A repeated index in the LLM's response
    // (e.g. "2,2,0,1") produced a duplicate entry in the final ranking (the
    // padding step only filled in *missing* indices, so a repeated one slipped
    // through twice) — a real correctness bug, not just a silent-masking one.
    // This version dedupes as it parses and logs a warning whenever the raw
    // response required any correction (non-numeric tokens, out-of-range
    // indices, duplicates, or a truncated list), instead of silently masking it.
    private static int[] ParseRanking(string? response, int max, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            logger?.LogWarning(
                "ChatModelReranker received an empty response; falling back to the original candidate order.");
            return Enumerable.Range(0, max).ToArray();
        }

        var seen = new HashSet<int>();
        var indices = new List<int>();
        var malformed = false;

        foreach (var part in response.Split(RankingSeparators))
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                continue;
            }

            if (int.TryParse(part.Trim(), out var idx) && idx >= 0 && idx < max)
            {
                if (!seen.Add(idx))
                {
                    malformed = true; // duplicate index in the response
                }
                else
                {
                    indices.Add(idx);
                }
            }
            else
            {
                malformed = true; // non-numeric or out-of-range token
            }
        }

        if (indices.Count < max)
        {
            malformed = true; // response didn't cover every candidate
            for (var i = 0; i < max; i++)
            {
                if (seen.Add(i))
                {
                    indices.Add(i);
                }
            }
        }

        if (malformed)
        {
            logger?.LogWarning(
                "ChatModelReranker response was malformed or incomplete (raw response: {Response}); " +
                "missing or duplicate indices were corrected by padding back the original candidate order.",
                response);
        }

        return indices.ToArray();
    }
}

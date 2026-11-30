using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.SupportAgent;

/// <summary>
/// What the scripted model does, written as one reactive rule so it answers any question of the scenario (and any
/// question typed in interactive mode) the way a well-prompted model would: check memory, search the knowledge base,
/// narrow into the best article, then answer from the passages and name the article. It decides only from what the tools
/// returned, so a change in retrieval changes the transcript. It is a stand-in for a model, not a model: the answer is
/// assembled from sentences of the passages, and the language preference only changes the framing.
/// </summary>
public static class SupportPolicy
{
    /// <summary>The text of the answer when the passages do not address the question.</summary>
    public const string NotFoundAnswer =
        "I could not find this in the Acme Notes help center, so I will not guess. I can hand your question to a human agent.";

    // Words every article contains; matching them says nothing about the topic of a question.
    private static readonly HashSet<string> ProductWords = new(StringComparer.Ordinal) { "acme", "note" };

    private static readonly Regex Preference = new(
        @"\b(reply|answer|respond|write)\b.*\b(portuguese|english|spanish)\b|^\s*i (use|prefer)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The rule: the next step for the current request, or <c>null</c> when the model would have nothing to do.</summary>
    public static ScriptStep? Decide(ScriptedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var question = request.LastUserText;
        var calls = CallsOfCurrentTurn(request);
        var done = calls.Select(call => call.Name).ToList();

        if (Preference.IsMatch(question))
        {
            return done.Count == 0
                ? ScriptStep.ToolCall("save_memory", new Dictionary<string, object?>
                {
                    ["content"] = "Language preference: the user uses the Portuguese interface and wants every reply in Portuguese.",
                    ["reason"] = "The user asked for this explicitly and it applies to every later conversation.",
                    ["category"] = "preference",
                    ["importance"] = 4
                })
                : ScriptStep.Text("Noted. I saved your language preference, so I will reply in Portuguese from now on.");
        }

        if (!done.Contains("search_memory"))
        {
            return ScriptStep.ToolCall("search_memory", new Dictionary<string, object?>
            {
                ["query"] = "language preference reply",
                ["limit"] = 3
            });
        }

        if (!done.Contains("search_knowledge_base"))
        {
            return ScriptStep.ToolCall("search_knowledge_base", new Dictionary<string, object?>
            {
                ["query"] = question,
                ["collection"] = SupportDesk.CollectionName
            });
        }

        var passages = RagToolResults.ParsePassages(calls.First(call => call.Name == "search_knowledge_base").Result);
        var best = passages.FirstOrDefault(passage => Overlap(question, passage.Content) >= 2);
        if (best is null)
        {
            return ScriptStep.Text(NotFoundAnswer);
        }

        if (!done.Contains("search_document"))
        {
            return ScriptStep.ToolCall("search_document", new Dictionary<string, object?>
            {
                ["documentId"] = best.DocumentId,
                ["query"] = FocusQuery(question),
                ["limit"] = 2
            });
        }

        var matches = RagToolResults.ParseDocumentMatches(calls.Last(call => call.Name == "search_document").Result);
        var evidence = string.Join('\n', matches.Select(match => match.Content));
        var sentences = BestSentences(question, string.IsNullOrWhiteSpace(evidence) ? best.Content : evidence, 2);
        var memory = calls.First(call => call.Name == "search_memory").Result;
        var portuguese = memory.Contains("\"found\":true", StringComparison.Ordinal)
            && memory.Contains("Portuguese", StringComparison.Ordinal);
        return ScriptStep.Text(portuguese
            ? $"Resposta em portugues, como voce pediu (fonte: \"{best.Title}\"): {sentences}"
            : $"Here is what the help center says (source: \"{best.Title}\"): {sentences}");
    }

    /// <summary>
    /// The number of distinct words of <paramref name="question"/> that also appear in <paramref name="passage"/>, not
    /// counting words every article has. A relevance check the model does by reading; the tools return the nearest passages
    /// whatever their score.
    /// </summary>
    public static int Overlap(string question, string passage)
    {
        var passageWords = BagOfWordsEmbeddingGenerator.Words(passage).ToHashSet(StringComparer.Ordinal);
        return TopicWords(question).Count(passageWords.Contains);
    }

    private static IReadOnlyList<string> TopicWords(string question)
        => BagOfWordsEmbeddingGenerator.Words(question).Where(word => !ProductWords.Contains(word)).Distinct().ToList();

    private static string FocusQuery(string question) => string.Join(' ', TopicWords(question));

    private static string BestSentences(string question, string text, int count)
    {
        var topic = TopicWords(question).ToHashSet(StringComparer.Ordinal);
        var sentences = Regex.Split(text, @"(?<=[.!?])\s+|\n+")
            .Select(sentence => sentence.Trim())
            .Where(sentence => sentence.Length > 0 && !sentence.StartsWith('#'))
            .Select((sentence, index) => (sentence, index, score: BagOfWordsEmbeddingGenerator.Words(sentence).Distinct().Count(topic.Contains)))
            .Where(item => item.score > 0)
            .OrderByDescending(item => item.score)
            .ThenBy(item => item.index)
            .Take(count)
            .OrderBy(item => item.index)
            .Select(item => item.sentence)
            .ToList();
        return sentences.Count == 0 ? text.Trim() : string.Join(' ', sentences);
    }

    private sealed record Call(string Name, string Result);

    private static List<Call> CallsOfCurrentTurn(ScriptedRequest request)
    {
        var lastUser = request.Messages.ToList().FindLastIndex(message => message.Role == ChatRole.User);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var calls = new List<Call>();
        foreach (var message in request.Messages.Skip(Math.Max(lastUser, 0) + 1))
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call:
                        names[call.CallId] = call.Name;
                        break;
                    case FunctionResultContent result:
                        calls.Add(new Call(
                            names.GetValueOrDefault(result.CallId, string.Empty),
                            result.Result switch
                            {
                                null => string.Empty,
                                string text => text,
                                JsonElement element => element.ToString(),
                                var other => JsonSerializer.Serialize(other)
                            }));
                        break;
                }
            }
        }

        return calls;
    }
}

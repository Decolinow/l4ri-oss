using System.ComponentModel;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.WhatsAppBot;

/// <summary>The tool of the <c>support-bot</c> agent: a lookup in a small Portuguese knowledge base.</summary>
public sealed class FaqTools(IReadOnlyDictionary<string, string> faq)
{
    /// <summary>Loads <c>data/faq.json</c> (topic key to answer) from the application folder.</summary>
    public static IReadOnlyDictionary<string, string> LoadFaq()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "data", "faq.json");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("data/faq.json is empty.");
    }

    /// <summary>Returns the answer for a topic key (<c>horario</c>, <c>entrega</c> or <c>troca</c>).</summary>
    [Description("Looks up the support answer for a topic: horario, entrega or troca.")]
    [ToolName("lookup_faq")]
    public string LookupFaq([Description("The topic key.")] string topic)
        => faq.TryGetValue(topic.Trim().ToLowerInvariant(), out var answer)
            ? answer
            : "Não há resposta para esse assunto na base de conhecimento.";
}

/// <summary>
/// The offline model of the support bot. It reads the last customer message the way a model would: it asks the
/// knowledge-base tool for a topic, then repeats the tool answer. Two magic words stand in for model trouble so the
/// fallback paths can be shown: a message containing <c>FALHA</c> makes the model call fail, and <c>DEMORA</c> makes it
/// hang until the run is cancelled by the worker's timeout. <see cref="RunCount"/> counts runs (a run starts with a
/// call whose last message is from the customer).
/// </summary>
public sealed class SupportBotChatClient : DelegatingChatClient
{
    private readonly TaskCompletionSource _hangStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _runs;

    /// <summary>Creates the client with its own scripted model and the rules of the support bot.</summary>
    public SupportBotChatClient()
        : this(new ScriptedChatClient("support-bot-model"))
    {
    }

    private SupportBotChatClient(ScriptedChatClient scripted)
        : base(scripted)
    {
        Scripted = scripted;
        scripted.WhenRequest(request =>
        {
            if (request.Messages.LastOrDefault()?.Role == ChatRole.Tool)
            {
                var result = request.LastToolResultText;
                return ScriptStep.Text(!result.Contains("\"status\":\"answered\"", StringComparison.Ordinal) ? result
                    : result.Contains("Vale-compra", StringComparison.Ordinal) ? "Certo, vou registrar o reembolso em vale-compra."
                    : "Certo, vou registrar o reembolso no cartão.");
            }

            var text = request.LastUserText.ToLowerInvariant();
            if (text.Contains("reembolso"))
            {
                return AskRefund();
            }

            if (text.Contains("horário") || text.Contains("horario") || text.Contains("atendimento"))
            {
                return Lookup("horario");
            }

            if (text.Contains("entrega") || text.Contains("prazo"))
            {
                return Lookup("entrega");
            }

            if (text.Contains("troca") || text.Contains("trocar"))
            {
                return Lookup("troca");
            }

            return ScriptStep.Text("Olá! Posso ajudar com horário de atendimento, entrega ou troca. Sobre o que você quer falar?");
        });
    }

    /// <summary>The scripted client underneath, with every request it was sent.</summary>
    public ScriptedChatClient Scripted { get; }

    /// <summary>Number of agent runs started so far.</summary>
    public int RunCount => Volatile.Read(ref _runs);

    /// <summary>Completes when a run whose message contains <c>DEMORA</c> has started waiting.</summary>
    public Task HangStarted => _hangStarted.Task;

    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = Prepare(messages);
        return base.GetResponseAsync(list, options, cancellationToken);
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = Prepare(messages);
        return Stream(list, options, cancellationToken);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> Stream(
        List<ChatMessage> list,
        ChatOptions? options,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var last = list.LastOrDefault();
        if (last?.Role == ChatRole.User)
        {
            var text = last.Text;
            if (text.Contains("DEMORA", StringComparison.Ordinal))
            {
                // Tells the scenario that the run is now waiting, so it can move the simulated clock past the run timeout.
                _hangStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken))
        {
            yield return update;
        }
    }

    private List<ChatMessage> Prepare(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var last = list.LastOrDefault();
        if (last?.Role == ChatRole.User)
        {
            Interlocked.Increment(ref _runs);
            if (last.Text.Contains("FALHA", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The model call failed (simulated).");
            }
        }

        return list;
    }

    // Each option carries a preview, which WhatsApp shows as a fixed-width block under it.
    private static ScriptStep AskRefund()
        => ScriptStep.ToolCall(UserQuestionTool.Name, new Dictionary<string, object?>
        {
            ["questions"] = JsonSerializer.SerializeToElement(new[]
            {
                new
                {
                    header = "Reembolso",
                    question = "Como você prefere receber o reembolso?",
                    options = new[]
                    {
                        new { label = "Cartão", preview = "Prazo: até 2 faturas" },
                        new { label = "Vale-compra", preview = "Prazo: na hora" }
                    }
                }
            })
        });

    private static ScriptStep Lookup(string topic)
        => ScriptStep.ToolCall("lookup_faq", new Dictionary<string, object?> { ["topic"] = topic });
}

/// <summary>
/// The sample's hand-back command. The adapter treats every handoff command as a request for a human and has no inbound
/// command that returns the conversation to the bot (<see cref="IHumanHandoffService.ResumeAutomationAsync"/> is for
/// the host's human tool). The sample observes inbound activity and resumes the bot when the customer writes
/// <see cref="Command"/>. The worker notifies observers before it checks the handoff, so the same message is then
/// answered by the bot.
/// </summary>
public sealed class HandBackObserver(
    IChannelConversationResolver resolver,
    IHumanHandoffService handoff) : IChannelActivityObserver
{
    /// <summary>The word that hands the conversation back to the bot.</summary>
    public const string Command = "bot";

    /// <inheritdoc />
    public async Task ObserveAsync(ChannelActivityObservation observation, CancellationToken cancellationToken)
    {
        if (!observation.IsInbound || !string.Equals(observation.Text?.Trim(), Command, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var all = ((InMemoryChannelConversationResolver)resolver).All;
        var conversation = all.FirstOrDefault(c =>
            c.ChannelAccountId == observation.ChannelAccountId
            && c.ExternalConversationId == observation.ExternalConversationId);
        if (conversation is not null)
        {
            await handoff.ResumeAutomationAsync(conversation.Id, cancellationToken);
        }
    }
}

/// <summary>Creates the <c>support-bot</c> agent definition.</summary>
public static class SupportBotAgent
{
    /// <summary>The system prompt (Portuguese, like the customers).</summary>
    public const string SystemPrompt =
        "Você é o assistente de atendimento de uma loja fictícia. Responda em português, de forma breve. " +
        "Use a ferramenta lookup_faq para responder sobre horário, entrega e troca. Nunca peça dados pessoais.";

    /// <summary>Builds the definition around the knowledge-base tool.</summary>
    public static AgentDefinition Create(ToolDescriptor faqTool, string chatClientName, string modelId)
        => AgentDefinitions.CreateDefault(
            name: "support-bot",
            description: "Answers customer questions from a small knowledge base.",
            systemPrompt: SystemPrompt,
            tools: [faqTool],
            chatClientName: chatClientName,
            modelId: modelId,
            tenantId: SampleHostDefaults.TenantId);
}

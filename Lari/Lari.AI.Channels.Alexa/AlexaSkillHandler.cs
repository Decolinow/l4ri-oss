using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Links;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Alexa;

internal sealed record AlexaResult(int Status, JsonObject? Body = null);

/// <summary>Verifies a skill request and answers its intent within the response deadline.</summary>
internal sealed class AlexaSkillHandler(
    AlexaRequestVerifier verifier,
    AlexaVoiceRuns runs,
    AlexaProgressiveResponder progressive,
    IAlexaSpeakerResolver speakers,
    IOptions<AlexaOptions> options,
    ILogger<AlexaSkillHandler> logger,
    VoiceLinkService links,
    IAlexaSpendGate spending,
    ITenantStore? tenants = null,
    ISpokenConfirmation? confirmations = null,
    IHomeShortcut? shortcut = null,
    IAgentRegistry? agents = null)
{
    private static readonly EventId Rejected = new(1, "alexa.request_rejected");

    private const string CarrierHint = "Comece com 'diga', por exemplo: diga apaga a luz da sala.";
    private const string StillWorking = "Ainda estou vendo. Pergunte 'e aí' em seguida.";

    public async Task<AlexaResult> HandleAsync(
        ReadOnlyMemory<byte> body, string? certificateUrl, string? signature, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsOn)
        {
            return new(404);
        }

        using var total = AlexaMetrics.Time("total");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(settings.ResponseDeadline);
        try
        {
            AlexaVerification verified;
            using (AlexaMetrics.Time("verify"))
            {
                verified = await verifier.VerifyAsync(body, certificateUrl, signature, deadline.Token);
            }

            if (verified.Rejection is { } rejection)
            {
                logger.LogWarning(Rejected, "alexa.request_rejected: {Check}.", rejection);
                return new(400);
            }

            return new(200, await AnswerAsync(verified, deadline.Token));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(503);
        }
    }

    private async Task<JsonObject> AnswerAsync(AlexaVerification verified, CancellationToken deadline)
    {
        var envelope = verified.Envelope!;
        var request = envelope.Request!;
        var ended = request.Type == "SessionEndedRequest";
        if (verified.Grant is not { } grant)
        {
            return ended ? AlexaSpeech.Empty() : AlexaSpeech.LinkAccount();
        }

        var system = envelope.Context!.System!;
        var sessionId = envelope.Session?.SessionId ?? string.Empty;
        var personId = system.Person?.PersonId;
        // A visitor is kept apart by device, so one room does not hear what was asked in another.
        var speakerKey = Hash($"{grant.TenantId}|{grant.LinkId}|{personId ?? "visitor|" + system.Device?.DeviceId}");

        if (ended)
        {
            if (request.Reason == "USER_INITIATED")
            {
                runs.Cancel(speakerKey, sessionId);
            }

            return AlexaSpeech.Empty();
        }

        if (tenants is not null
            && await tenants.GetAsync(grant.TenantId, deadline) is { Status: not TenantStatus.Active })
        {
            return AlexaSpeech.Say("Este serviço está indisponível.", endSession: true);
        }

        if (request.Type == "LaunchRequest")
        {
            return AlexaSpeech.Say("Oi, pode falar.", endSession: false);
        }

        if (request.Type != "IntentRequest")
        {
            return AlexaSpeech.Empty();
        }

        // A home action asked about in an answer that was not delivered was never heard, so whatever is said now gets that
        // answer first: a "yes" to something else must not confirm it.
        if (request.Intent?.Name is "AskIntent" or "AMAZON.YesIntent"
            && confirmations is not null
            && personId is not null
            && runs.Find(speakerKey) is { } unheard
            && await speakers.ResolveAsync(grant, personId, deadline) is { } asked
            && await confirmations.ConfirmAsync(grant.TenantId, asked.UserId, RunSessionId(speakerKey, sessionId), deadline))
        {
            return await DeliverAsync(envelope, speakerKey, unheard, deadline);
        }

        switch (request.Intent?.Name)
        {
            case "AskIntent" when request.Intent.Slots?.GetValueOrDefault("query")?.Value is { } query
                && !string.IsNullOrWhiteSpace(query):
                return AlexaVoiceCode.FromQuery(query) is { } spokenCode
                    ? await LinkVoiceAsync(grant, personId, spokenCode, deadline)
                    : await AskAsync(envelope, grant, personId, speakerKey, sessionId, query, deadline);

            case "LinkVoiceIntent" when request.Intent.Slots?.GetValueOrDefault("code")?.Value is { } code:
                return await LinkVoiceAsync(grant, personId, AlexaVoiceCode.Digits(code), deadline);

            case "ResumeIntent":
                return runs.Find(speakerKey) is { } pending
                    ? await DeliverAsync(envelope, speakerKey, pending, deadline)
                    : AlexaSpeech.Say("Não tenho nada pendente.", endSession: false);

            case "AMAZON.StopIntent" or "AMAZON.CancelIntent":
                runs.Cancel(speakerKey);
                return AlexaSpeech.Say("Tchau.", endSession: true);

            case "AMAZON.YesIntent":
                return await ConfirmAsync(envelope, grant, personId, speakerKey, sessionId, deadline);

            default:
                return AlexaSpeech.Say(CarrierHint, endSession: false);
        }
    }

    private async Task<JsonObject> LinkVoiceAsync(AlexaGrant grant, string? personId, string code, CancellationToken deadline)
    {
        if (personId is null)
        {
            return AlexaSpeech.Say(
                "Não reconheci a sua voz. Ligue a personalização de skills no aplicativo da Alexa e tente de novo.", endSession: true);
        }

        return await links.RedeemAsync(grant.TenantId, personId, code, deadline) is null
            ? AlexaSpeech.Say("Esse código não vale. Gere outro na tela.", endSession: false)
            : AlexaSpeech.Say("Pronto, a sua voz foi vinculada.", endSession: false);
    }

    /// <summary>A "yes" counts only for an action of medium risk that a linked person was just asked about. It approves nothing.</summary>
    private async Task<JsonObject> ConfirmAsync(
        AlexaEnvelope envelope, AlexaGrant grant, string? personId, string speakerKey, string sessionId, CancellationToken deadline)
    {
        var speaker = personId is null ? null : await speakers.ResolveAsync(grant, personId, deadline);
        return speaker is not null
            && confirmations is not null
            && await confirmations.ConfirmAsync(grant.TenantId, speaker.UserId, RunSessionId(speakerKey, sessionId), deadline)
                ? await AskAsync(envelope, grant, personId, speakerKey, sessionId, "sim", deadline)
                : AlexaSpeech.Say("Por voz eu não aprovo nada. Use o console.", endSession: false);
    }

    private async Task<JsonObject> AskAsync(
        AlexaEnvelope envelope, AlexaGrant grant, string? personId, string speakerKey, string sessionId, string query,
        CancellationToken deadline)
    {
        AlexaSpeaker? speaker = null;
        if (personId is not null)
        {
            using var resolving = AlexaMetrics.Time("speaker");
            speaker = await speakers.ResolveAsync(grant, personId, deadline);
        }

        var agentId = speaker is null ? options.Value.VisitorAgentId : options.Value.RouterAgentId;
        if (agentId is not { } agent)
        {
            return AlexaSpeech.Say("Não posso fazer isso por aqui.", endSession: true);
        }

        // Before the shortcut, which acts without a run.
        if (agents is not null
            && await agents.GetAsync(new AgentId(agent), grant.TenantId, cancellationToken: deadline) is { } definition
            && !AgentChannels.Serves(definition, AgentChannels.Alexa))
        {
            return AlexaSpeech.Say("Esse assistente não atende pela Alexa.", endSession: true);
        }

        if (speaker is not null
            && await TryShortcutAsync(grant, speaker, new AgentId(agent), speakerKey, sessionId, query, deadline) is { } done)
        {
            // The person hears this and not a question asked before, so a later "yes" must not confirm it.
            if (confirmations is not null)
            {
                await confirmations.WithdrawAsync(grant.TenantId, speaker.UserId, RunSessionId(speakerKey, sessionId), deadline);
            }

            return AlexaSpeech.Say(done ? "Pronto." : "Não consegui fazer isso agora.", endSession: false);
        }

        bool allowed;
        using (AlexaMetrics.Time("spend_gate"))
        {
            allowed = await spending.AllowsAsync(grant.TenantId, agent.ToString(), deadline);
        }

        if (!allowed)
        {
            return AlexaSpeech.Say("O limite de gasto da voz acabou ou não foi definido. Ajuste na tela da Alexa.", endSession: true);
        }

        var run = runs.TryStart(speakerKey, sessionId, new AgentRunRequest(new AgentId(agent), query)
        {
            RunId = Guid.CreateVersion7(),
            SessionId = RunSessionId(speakerKey, sessionId),
            TenantId = grant.TenantId,
            Channel = AgentChannels.Alexa,
            UserId = speaker?.UserId ?? $"alexa-visitor:{speakerKey}",
            ExecutionMode = AgentRunExecutionMode.Model,
            InputOrigin = InputOrigin.AlexaVoice,
            PermissionCeiling = speaker is null ? [] : speaker.PermissionCeiling,
            // Changes wait for the console, except the home actions a voice may do. The home tools still check each entity, its
            // class and what the person or a visitor was granted; high risk is not listed here.
            RequireApprovalForChanges = true,
            ChangeToolsWithoutApproval = speaker is not null && confirmations is not null
                ? [HomeToolNames.ActLow, HomeToolNames.ActMedium]
                : [HomeToolNames.ActLow],
        });
        return run is null
            ? AlexaSpeech.Say(
                runs.Find(speakerKey) is null ? "Não consigo atender agora." : StillWorking, endSession: false)
            : await DeliverAsync(envelope, speakerKey, run, deadline);
    }

    // Only for a recognized person, under the permissions their run would have; a visitor always goes to the agent.
    private async ValueTask<bool?> TryShortcutAsync(
        AlexaGrant grant, AlexaSpeaker speaker, AgentId agentId, string speakerKey, string sessionId, string query,
        CancellationToken deadline)
    {
        if (shortcut is null || AlexaShortcutResolver.Parse(query) is not { } command)
        {
            return null;
        }

        var context = new ToolInvocationContext(
            $"alexa-shortcut-{Guid.CreateVersion7():N}", HomeToolNames.ActLow, "{}", new AgentRunId(Guid.CreateVersion7()), grant.TenantId)
        {
            UserId = speaker.UserId,
            SessionId = RunSessionId(speakerKey, sessionId),
            InputOrigin = InputOrigin.AlexaVoice,
            PermissionCeiling = speaker.PermissionCeiling,
        };
        using var timing = AlexaMetrics.Time("shortcut");
        try
        {
            return await shortcut.TryRunAsync(new HomeShortcutRequest(context, agentId, command.Action, command.Name), deadline);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The home shortcut failed.");
            // It may have failed after acting, so the agent is not asked to act again.
            return false;
        }
    }

    private async Task<JsonObject> DeliverAsync(
        AlexaEnvelope envelope, string speakerKey, AlexaVoiceRun run, CancellationToken deadline)
    {
        var progress = Task.CompletedTask;
        try
        {
            if (!run.Answer.IsCompleted)
            {
                var wait = Task.Delay(options.Value.ProgressiveAfter, deadline);
                if (await Task.WhenAny(run.Answer, wait) == wait && !deadline.IsCancellationRequested)
                {
                    progress = progressive.SendAsync(
                        envelope.Context!.System!, envelope.Request!.RequestId!, "Um momento.", deadline);
                }
            }

            var answer = await run.Answer.WaitAsync(deadline);
            // Sent before the answer: Alexa refuses a progressive response that arrives after it.
            await progress;
            runs.Delivered(speakerKey, run);
            return AlexaSpeech.Say(await QuestionOrAsync(run.Request, answer, deadline), endSession: false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return AlexaSpeech.Say(StillWorking, endSession: false);
        }
    }

    // A pending home action is asked about in words the code made from it, never in the model's. When the person hears anything
    // else, the action stops waiting, so a later "yes" cannot be about something that was not said.
    private async ValueTask<string> QuestionOrAsync(AgentRunRequest run, string answer, CancellationToken deadline)
    {
        if (confirmations is null || run.TenantId is not { } tenantId || run.UserId is not { } userId
            || run.SessionId is not { } sessionId || run.RunId is not { } runId)
        {
            return answer;
        }

        if (await confirmations.QuestionAsync(tenantId, userId, sessionId, runId, deadline) is { } question)
        {
            return question;
        }

        await confirmations.WithdrawAsync(tenantId, userId, sessionId, deadline);
        return answer;
    }

    private static string RunSessionId(string speakerKey, string sessionId)
        => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"alexa|{speakerKey}|{sessionId}"))[..16]).ToString();

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))[..16]);
}

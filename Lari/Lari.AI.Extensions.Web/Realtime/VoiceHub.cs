using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Voice;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.Hubs;

/// <summary>
/// SignalR hub of conversation mode, at <c>/hubs/lari/voice</c>. Authentication and tenant claim as on the run hub.
/// </summary>
/// <remarks>
/// <para>Flow: <c>StartSession</c>, then per turn <c>SendAudio</c> while the user speaks and <c>EndUtterance</c> at the silence. The
/// transcript arrives as <see cref="VoiceConversationEvents.Final"/>; the client starts the run through <c>POST api/lari/runs</c> with
/// that text and input origin, then calls <c>SpeakRun</c>, and the reply arrives as <see cref="VoiceConversationEvents.Segment"/> events
/// while the run streams. To interrupt, stop playback and call <c>Interrupt</c> before sending the new audio. Approvals are given on
/// screen only.</para>
/// <para>Methods: <c>StartSession(VoiceConversationOptions?)</c> returns <see cref="VoiceConversationInfo"/>;
/// <c>SendAudio(bytes)</c>; <c>EndUtterance()</c> returns the turn id or null; <c>SpeakRun(runId, turnId?)</c>; <c>Interrupt()</c>;
/// <c>ReportTiming(turnId?, stage, milliseconds)</c>; <c>StopSession()</c>. No method waits for a transcript or for speech: those are
/// the events named in <see cref="VoiceConversationEvents"/>. A refused call fails with a <see cref="HubException"/> whose message is
/// <c>code: text</c> (<c>voice_not_configured</c>, <c>voice_consent_required</c>, <c>voice_invalid_options</c>,
/// <c>voice_session_not_started</c>, <c>voice_daily_minutes_exhausted</c>, <c>voice_engine_unavailable</c>), or with
/// <c>Access denied.</c> or <c>Run not found or access denied.</c></para>
/// </remarks>
[Authorize]
public sealed class VoiceHub(
    VoiceConversationRegistry? conversations = null,
    IVoiceActivityStore? activity = null,
    IRunStore? runs = null,
    IEffectiveAccessResolver? accessResolver = null,
    HubAccessWatcher? accessWatcher = null) : Hub
{
    /// <summary>Registers the connection with the access watcher.</summary>
    public override Task OnConnectedAsync()
    {
        accessWatcher?.Register(Context);
        return base.OnConnectedAsync();
    }

    /// <summary>Ends the session of a connection that closed.</summary>
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        accessWatcher?.Unregister(Context.ConnectionId);
        if (conversations is not null)
            await conversations.EndAsync(Context.ConnectionId, null);
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>Opens a conversation. Needs <c>lari.runs.execute</c> and the accepted voice notice.</summary>
    public async Task<VoiceConversationInfo> StartSession(VoiceConversationOptions? options = null)
    {
        var services = Context.GetHttpContext()?.RequestServices;
        if (conversations is null || activity is null || services is null
            || services.GetService<IVoiceInputService>() is null || services.GetService<IVoiceReplyService>() is null)
            throw Refuse("voice_not_configured", "Voice is not configured on this host.");

        var (tenantId, userId) = await CallerAsync();
        if ((await activity.GetConsentAsync(tenantId, userId, Context.ConnectionAborted))?.Version != VoiceController.ConsentVersion)
            throw Refuse("voice_consent_required", "Accept the voice notice before recording.");

        options ??= new VoiceConversationOptions();
        if (options.Speed is { } speed && !(speed >= VoicePreferences.MinSpeed && speed <= VoicePreferences.MaxSpeed))
            throw Refuse("voice_invalid_options", "The speed is out of range.");

        // The hub instance ends with this call, so the session keeps the hub context instead.
        var hub = services.GetRequiredService<IHubContext<VoiceHub>>();
        try
        {
            return await conversations.StartAsync(
                Context.ConnectionId, tenantId, userId, options, new ClientSink(hub, Context.ConnectionId), Context.ConnectionAborted);
        }
        catch (VoiceRefusedException refused)
        {
            throw Refuse(ConversationSession.CodeOf(refused.Reason), refused.Message);
        }
    }

    /// <summary>Takes a piece of the audio being said: mono 16 kHz 16-bit PCM, at most <see cref="ConversationSession.MaxChunkBytes"/> bytes.</summary>
    public Task SendAudio(byte[] pcm) => Session().AppendAudioAsync(pcm);

    /// <summary>Ends the utterance.</summary>
    public Task<string?> EndUtterance() => Session().EndUtteranceAsync();

    /// <summary>Reads the reply of the caller's run aloud as it streams.</summary>
    public async Task SpeakRun(Guid runId, string? turnId = null)
    {
        var session = Session();
        var (tenantId, userId) = await CallerAsync();
        var run = runs is null ? null : await runs.GetAsync(new AgentRunId(runId), tenantId, Context.ConnectionAborted);
        if (run is null || !string.Equals(run.UserId, userId, StringComparison.Ordinal))
            throw new HubException("Run not found or access denied.");
        session.SpeakRun(run, turnId);
    }

    /// <summary>Stops the speech of the reply; the run goes on.</summary>
    public Task Interrupt()
    {
        Session().Interrupt();
        return Task.CompletedTask;
    }

    /// <summary>Records a stage the client measured (<c>voice.vad_end</c>, <c>voice.playback_start</c>, <c>voice.barge_in</c>).</summary>
    public Task ReportTiming(string? turnId, string stage, double milliseconds) => Session().ReportTimingAsync(turnId, stage, milliseconds);

    /// <summary>Closes the conversation.</summary>
    public Task StopSession() => conversations?.EndAsync(Context.ConnectionId, "stopped") ?? Task.CompletedTask;

    private ConversationSession Session()
        => conversations?.Find(Context.ConnectionId) ?? throw Refuse("voice_session_not_started", "Start a voice session first.");

    // Resolved again on each call that opens or reads something, so a change of access applies to an open connection.
    private async ValueTask<(string TenantId, string UserId)> CallerAsync()
    {
        var tenantId = Context.User?.FindFirstValue(LariClaimTypes.TenantId);
        var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
            throw new HubException("Access denied.");

        var allowed = accessResolver is null
            ? LariAuthorization.Has(Context.User!, LariPermissions.RunsExecute)
            : (await accessResolver.ResolveAsync(tenantId, userId, Context.ConnectionAborted))?.Holds(LariPermissions.RunsExecute) == true;
        return allowed ? (tenantId, userId) : throw new HubException("Access denied.");
    }

    private static HubException Refuse(string code, string message) => new($"{code}: {message}");

    private sealed class ClientSink(IHubContext<VoiceHub> hub, string connectionId) : IConversationSink
    {
        public Task SendAsync(string method, object payload, CancellationToken cancellationToken)
            => hub.Clients.Client(connectionId).SendAsync(method, payload, cancellationToken);
    }
}

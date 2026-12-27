using System.Collections.Concurrent;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Voice;

/// <summary>The open conversation sessions, one per connection, each with its own service scope.</summary>
public sealed class VoiceConversationRegistry(IServiceScopeFactory scopes, ILogger<VoiceConversationRegistry>? logger = null) : IAsyncDisposable
{
    private static readonly TimeSpan ExpiryCheck = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, ConversationSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>The session of the connection, or <c>null</c>.</summary>
    public ConversationSession? Find(string connectionId)
        => _sessions.TryGetValue(connectionId, out var session) && !session.Ended ? session : null;

    /// <summary>Starts the session of a connection, replacing an earlier one.</summary>
    /// <exception cref="VoiceRefusedException">The user has no voice minutes left or the engine is unavailable.</exception>
    public async Task<VoiceConversationInfo> StartAsync(
        string connectionId,
        string tenantId,
        string userId,
        VoiceConversationOptions options,
        IConversationSink sink,
        CancellationToken cancellationToken = default)
    {
        await EndAsync(connectionId, null).ConfigureAwait(false);

        var scope = scopes.CreateAsyncScope();
        ConversationSession? session = null;
        try
        {
            var services = scope.ServiceProvider;
            session = new ConversationSession(
                tenantId,
                userId,
                options,
                new ConversationDependencies(
                    services.GetRequiredService<IVoiceSettingsStore>(),
                    services.GetRequiredService<IVoiceActivityStore>(),
                    services.GetRequiredService<IVoiceInputService>(),
                    services.GetRequiredService<IVoiceReplyService>(),
                    services.GetRequiredService<IRunStore>(),
                    services.GetRequiredService<IAgentRunEventStore>(),
                    services.GetRequiredService<IRunEventBus>())
                {
                    Streaming = services.GetService<IStreamingTranscriptionClientProvider>(),
                    Archive = services.GetService<IVoiceAudioArchive>(),
                    Audit = services.GetService<ISecurityAuditStore>(),
                    Clock = services.GetService<TimeProvider>() ?? TimeProvider.System,
                    Logger = logger,
                },
                sink);
            var started = session;
            session.OnEnded = async () =>
            {
                _sessions.TryRemove(new KeyValuePair<string, ConversationSession>(connectionId, started));
                await scope.DisposeAsync().ConfigureAwait(false);
            };
            var info = await session.StartAsync(cancellationToken).ConfigureAwait(false);
            _sessions[connectionId] = session;
            _ = Task.Run(() => WatchAsync(started), CancellationToken.None);
            return info;
        }
        catch
        {
            if (session is not null)
                await session.DisposeAsync().ConfigureAwait(false);
            else
                await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Ends the session of the connection, when there is one.</summary>
    public Task EndAsync(string connectionId, string? reason)
        => _sessions.TryRemove(connectionId, out var session) ? session.EndAsync(reason) : Task.CompletedTask;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var connectionId in _sessions.Keys)
            await EndAsync(connectionId, null).ConfigureAwait(false);
    }

    private async Task WatchAsync(ConversationSession session)
    {
        using var timer = new PeriodicTimer(ExpiryCheck);
        while (!session.Ended && await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            try
            {
                await session.ExpireIfDueAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "A voice session could not be ended.");
            }
        }
    }
}

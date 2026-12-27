using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Providers.Recording;

/// <summary>Adds recording and replay to a chat client pipeline. Nothing is recorded without one of these calls.</summary>
public static class RecordingChatClientBuilderExtensions
{
    /// <summary>Records the calls that pass this point to <paramref name="path"/> (<see cref="RecordingChatClient"/>).</summary>
    public static ChatClientBuilder UseLariRecording(this ChatClientBuilder builder, string path, ChatRecordingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(inner => new RecordingChatClient(inner, path, options));
    }

    /// <summary>
    /// Answers from the recording at <paramref name="path"/> instead of the wrapped client (<see cref="ReplayChatClient"/>);
    /// with <paramref name="strict"/> a request that differs from the recorded one is an error.
    /// </summary>
    public static ChatClientBuilder UseLariReplay(
        this ChatClientBuilder builder, string path, bool strict = false, ChatRecordingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use(_ => new ReplayChatClient(path, options) { Strict = strict });
    }
}

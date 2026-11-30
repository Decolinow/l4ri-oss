using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Conversations.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// The value that tells whether an external CLI session saw exactly the conversation a new turn continues. It identifies the last
/// exchange (the message before it and the user text) instead of counting messages, so it keeps matching once the history window
/// stops growing, and it changes when an earlier exchange is edited.
/// </summary>
public static class CliHistoryCursor
{
    /// <summary>The cursor to commit after a turn that answered <paramref name="input"/> on top of <paramref name="history"/>.</summary>
    public static int Next(IReadOnlyList<ChatMessageRecord> history, string input) =>
        Hash(history.Count > 0 ? history[^1].Id : Guid.Empty, input);

    /// <summary>
    /// The cursor a session must hold to be resumed for a turn whose earlier conversation is <paramref name="history"/>: the one
    /// committed by the turn that produced its last user and assistant message. 0 (never stored) when the history does not end
    /// with such an exchange.
    /// </summary>
    public static int Expected(IReadOnlyList<ChatMessageRecord> history)
    {
        if (history.Count < 2 || history[^2].Role != ChatRole.User || history[^1].Role != ChatRole.Assistant) return 0;
        return Hash(history.Count >= 3 ? history[^3].Id : Guid.Empty, history[^2].Content ?? string.Empty);
    }

    private static int Hash(Guid anchor, string text)
    {
        // A long message is stored in its canonical form but handed to the CLI in the delivery its profile allows: both compare as one.
        var canonical = Lari.AI.Runtime.Conversations.LargeInput.LargeInputNotice.Canonicalize(text);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(anchor.ToString("N") + "\n" + canonical));
        return Math.Max(1, BinaryPrimitives.ReadInt32BigEndian(digest) & int.MaxValue);
    }
}

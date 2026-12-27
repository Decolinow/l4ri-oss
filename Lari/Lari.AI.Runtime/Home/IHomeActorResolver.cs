using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Home;

/// <summary>Says who is behind a home tool call: the user, profile and channel. A host with profiles or voice linking replaces the default.</summary>
public interface IHomeActorResolver
{
    /// <summary>The actor of the call.</summary>
    ValueTask<HomeActor> ResolveAsync(ToolInvocationContext context, CancellationToken cancellationToken = default);
}

/// <summary>
/// Everyone is a guest: a call does not say whether it came from a signed-in console session, so nobody is assumed to be an adult.
/// A host that can prove who asks registers its own resolver.
/// </summary>
public sealed class DefaultHomeActorResolver(RunChannelMarks? marks = null) : IHomeActorResolver
{
    /// <inheritdoc />
    public ValueTask<HomeActor> ResolveAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var voice = context.InputOrigin != Core.Voice.Domain.InputOrigin.Typed;
        var channel = HomeChannels.Of(context.InputOrigin, marks?.Find(context.RunId.Value));
        return ValueTask.FromResult(string.IsNullOrWhiteSpace(context.UserId)
            ? HomeActor.ForUnrecognizedVoice(context.TenantId, channel)
            : HomeActor.ForUser(context.TenantId, context.UserId, HomeProfile.Guest, channel, voice));
    }
}

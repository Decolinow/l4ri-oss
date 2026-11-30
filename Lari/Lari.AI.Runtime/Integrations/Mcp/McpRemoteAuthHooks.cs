namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// What a remote client does when an OAuth-protected server rejects its request. <see cref="OnUnauthorized"/> runs once on a
/// <c>401</c> and returns true when a fresh token is stored, so the request is repeated once (a <c>401</c> is answered before the
/// server runs anything, so a tool call is safe to repeat; this is a different rule from the <c>404</c> session reconnect and from a
/// timeout). <see cref="OnInsufficientScope"/> runs on <c>403</c> with <c>error="insufficient_scope"</c> and records the scopes the
/// server asked for; the request is not repeated.
/// </summary>
public sealed record McpRemoteAuthHooks(
    Func<CancellationToken, ValueTask<bool>>? OnUnauthorized,
    Func<IReadOnlyList<string>, CancellationToken, ValueTask>? OnInsufficientScope);

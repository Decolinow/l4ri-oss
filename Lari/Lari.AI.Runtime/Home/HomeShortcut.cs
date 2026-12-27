using System.Globalization;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Runtime.Tools.Pipeline;

namespace Lari.AI.Runtime.Home;

/// <summary>
/// Acts only when exactly one entity of the home has the spoken name, it is granted to the actor and the action on it is low risk.
/// The call is the agent's own <c>home.act_low</c> call, made without the model: the agent has to list the tool, and the tool call
/// pipeline has to accept it with no approval. Everything else is left to the agent.
/// </summary>
public sealed class HomeShortcut(HomePolicy policy, IHomeAutomationClient client, IAgentRegistry agents, IToolCallPipeline pipeline)
    : IHomeShortcut
{
    /// <inheritdoc />
    public async ValueTask<bool?> TryRunAsync(HomeShortcutRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var context = request.Context;
        var name = Normalize(request.Name);
        var agent = await agents.GetAsync(request.AgentId, context.TenantId, null, cancellationToken).ConfigureAwait(false);
        if (agent is not { IsEnabled: true }
            || !agent.Tools.Any(tool => string.Equals(tool.Name, HomeToolNames.ActLow, StringComparison.OrdinalIgnoreCase))
            || name.Length == 0
            || await policy.CheckOnlineAsync(context.TenantId, cancellationToken).ConfigureAwait(false) is not null)
            return null;

        // Entities that are not granted count too: a shared name is ambiguous whoever asks.
        var matches = (await client.ListEntitiesAsync(context.TenantId, cancellationToken).ConfigureAwait(false))
            .Where(entity => Normalize(entity.Name) == name)
            .Take(2)
            .ToList();
        if (matches is not [{ HasSuspiciousName: false } match])
            return null;

        var (access, _, _) = await policy.CheckAsync(context, match.EntityId, request.Action, cancellationToken).ConfigureAwait(false);
        if (access is not { Risk: HomeRiskClass.Low })
            return null;

        var invocation = context with
        {
            ToolName = HomeToolNames.ActLow,
            Arguments = JsonSerializer.Serialize(new { entityId = match.EntityId, action = request.Action })
        };
        var prepared = await pipeline.PrepareAsync(
            new ToolCallRequest(invocation, ToolCallOrigin.ModelLoop)
            {
                Agent = agent,
                VisibleToolNames = [HomeToolNames.ActLow],
                RequireApprovalForChanges = true,
                ChangeToolsWithoutApproval = [HomeToolNames.ActLow]
            },
            cancellationToken).ConfigureAwait(false);
        if (prepared.Status != ToolCallStatus.Ready)
            return null;

        // Not the caller's token: an action under way has to reach its audit record.
        var call = await pipeline.InvokeAsync(prepared, CancellationToken.None).AsTask()
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        if (call.Status == ToolCallStatus.Limited)
            return null;
        if (call.Status != ToolCallStatus.Completed || call.Result.IsError)
            return false;

        try
        {
            using var document = JsonDocument.Parse(call.Result.Response);
            return document.RootElement.TryGetProperty("status", out var status) && status.GetString() == "done";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Normalize(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : ' ');
        }

        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}

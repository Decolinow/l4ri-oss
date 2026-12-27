using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.BuiltIn;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Conventions shared with the model clients (they do not reference the runtime, so these are plain strings) for code execution
/// on the provider's servers.
/// </summary>
internal static class CodeExecutionConventions
{
    // ChatOptions.AdditionalProperties: the agent asks for code execution.
    public const string OptionKey = "lari.tools.code_execution";
    // AITool.AdditionalProperties: the tool may be called from that code.
    public const string AllowCodeCallerKey = "lari.tool.allow_code";
    // AIContent.AdditionalProperties of a reasoning content: the client's record of a turn that used server tools.
    public const string TurnReplayKey = "lari.reasoning.turn_replay";

    /// <summary>The ids of the tool calls a recorded turn (<see cref="TurnReplayKey"/>) says were made from code.</summary>
    public static IReadOnlySet<string> CalledFromCode(IEnumerable<ChatMessage> messages)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var record = messages.LastOrDefault(message => message.Role == ChatRole.Assistant)?.Contents.OfType<TextReasoningContent>()
            .Select(content => content.AdditionalProperties?.TryGetValue(TurnReplayKey, out var value) == true ? value?.ToString() : null)
            .LastOrDefault(value => value is not null);
        if (record is null)
        {
            return ids;
        }

        try
        {
            using var document = JsonDocument.Parse(record);
            foreach (var block in document.RootElement.GetProperty("blocks").EnumerateArray())
            {
                if (block.TryGetProperty("caller", out var caller) && caller.ValueKind == JsonValueKind.Object
                    && caller.TryGetProperty("type", out var type) && type.GetString() != "direct"
                    && block.TryGetProperty("id", out var id) && id.GetString() is { } callId)
                {
                    ids.Add(callId);
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // A record the client cannot read is not replayed either.
        }

        return ids;
    }

    /// <summary>
    /// Only a tool released with <see cref="ToolDescriptor.AllowCodeCalls"/> that reads, needs no approval and returns at once may be called from code. Every other tool is called by the
    /// model itself, where a person can be asked. The call from code still goes through the same permission and approval checks.
    /// </summary>
    public static bool MayBeCalledFromCode(ToolDescriptor tool)
        => tool.AllowCodeCalls
            && !tool.Strict
            && tool.Risk == ToolRisk.ReadOnly
            && !tool.EffectiveRequiresApproval
            && !tool.IsPaid
            && tool.ExecutionMode == ToolExecutionMode.Inline
            // Reading a skill offers new tools, which a call made from code cannot use.
            && tool.Name != SkillTools.ReadSkillToolName
            && tool.Name != UserQuestionTool.Descriptor.Name;
}

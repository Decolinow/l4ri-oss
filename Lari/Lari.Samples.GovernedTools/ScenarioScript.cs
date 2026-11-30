using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.GovernedTools;

/// <summary>
/// The scripted model of the example. One reactive rule reads a tag at the start of the user's message (for example
/// <c>[refund]</c>) and the number of tool results already in the conversation, and answers with the next step of that
/// scenario. A resumed run sees the same conversation plus the tool result, so the same rule continues it.
/// </summary>
public static class ScenarioScript
{
    /// <summary>The tags of the scenarios.</summary>
    public static class Tags
    {
        /// <summary>Read only tool, then a write tool.</summary>
        public const string Matrix = "[matrix]";

        /// <summary>A destructive tool that needs approval.</summary>
        public const string Refund = "[refund]";

        /// <summary>A privileged tool that needs a second person.</summary>
        public const string Rotate = "[rotate]";

        /// <summary>A privileged tool asked by a caller without the permission.</summary>
        public const string Denied = "[denied]";

        /// <summary>The placeholder trust boundary.</summary>
        public const string Placeholders = "[placeholders]";

        /// <summary>A run with several model calls, for the budget.</summary>
        public const string Budget = "[budget]";

        /// <summary>The managed API tool and the MCP tool.</summary>
        public const string Managed = "[managed]";
    }

    /// <summary>Installs the rule on the host's scripted client.</summary>
    public static void Install(GovernedHost host)
        => host.Chat.WhenRequest(request => Decide(request, host.Names));

    private static ScriptStep? Decide(ScriptedRequest request, ManagedNames names)
    {
        var text = request.LastUserText;
        var done = ToolResultCount(request);

        if (text.StartsWith(Tags.Matrix, StringComparison.Ordinal))
        {
            return done switch
            {
                0 => ScriptStep.ToolCall("lookup_order", new Dictionary<string, object?> { ["orderId"] = "ORD-1001" }, "call-m-1"),
                1 => ScriptStep.ToolCall("add_note", new Dictionary<string, object?> { ["orderId"] = "ORD-1001", ["note"] = "checked by the assistant" }, "call-m-2"),
                _ => ScriptStep.Text("The order was checked and a note was added.")
            };
        }

        if (text.StartsWith(Tags.Refund, StringComparison.Ordinal))
        {
            return done == 0
                ? ScriptStep.ToolCall("refund_order", new Dictionary<string, object?> { ["orderId"] = "ORD-1001", ["reason"] = "damaged item" }, "call-r-1")
                : ScriptStep.Text($"Result of the refund: {request.LastToolResultText}");
        }

        if (text.StartsWith(Tags.Rotate, StringComparison.Ordinal) || text.StartsWith(Tags.Denied, StringComparison.Ordinal))
        {
            return done == 0
                ? ScriptStep.ToolCall("rotate_api_key", new Dictionary<string, object?> { ["keyName"] = "reporting" }, "call-k-1")
                : ScriptStep.Text($"Result of the rotation: {request.LastToolResultText}");
        }

        if (text.StartsWith(Tags.Placeholders, StringComparison.Ordinal))
        {
            return done == 0
                ? ScriptStep.ToolCall("lookup_order", new Dictionary<string, object?> { ["orderId"] = "ORD-PH" }, "call-p-1")
                : ScriptStep.Text("Noted.");
        }

        if (text.StartsWith(Tags.Budget, StringComparison.Ordinal))
        {
            return done < 2
                ? ScriptStep.ToolCall("lookup_order", new Dictionary<string, object?> { ["orderId"] = $"ORD-B{done}" }, $"call-b-{done}")
                : ScriptStep.Text("All orders checked.");
        }

        if (text.StartsWith(Tags.Managed, StringComparison.Ordinal))
        {
            return done switch
            {
                0 when names.ApiTool is not null => ScriptStep.ToolCall(names.ApiTool, new Dictionary<string, object?> { ["orderId"] = "ORD-1001" }, "call-x-1"),
                1 when names.McpTool is not null => ScriptStep.ToolCall(names.McpTool, new Dictionary<string, object?> { ["sku"] = "SKU-7" }, "call-x-2"),
                _ => ScriptStep.Text("Both integrations answered.")
            };
        }

        return null;
    }

    private static int ToolResultCount(ScriptedRequest request)
        => request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Count();
}

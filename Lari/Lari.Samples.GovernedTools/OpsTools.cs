using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.Samples.GovernedTools;

/// <summary>
/// The synthetic tools of the example, one per risk level. They only change fields of this object, so a run can show which
/// tools really ran.
/// </summary>
public sealed class OpsTools
{
    /// <summary>The permission a caller needs to write a note.</summary>
    public const string NotesPermission = "sample.notes.write";

    private readonly List<string> _log = [];

    /// <summary>What ran, in order (tool name and the key argument; never a secret).</summary>
    public IReadOnlyList<string> Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToArray();
            }
        }
    }

    /// <summary>How many times <paramref name="toolName"/> ran.</summary>
    public int Count(string toolName) => Log.Count(entry => entry.StartsWith(toolName + ":", StringComparison.Ordinal));

    [System.ComponentModel.Description("Looks up a synthetic order and returns its status. Read only.")]
    [LariTool("lookup_order", Risk = ToolRisk.ReadOnly)]
    public string LookupOrder(string orderId)
    {
        Record("lookup_order", orderId);
        // A tool result is untrusted text: a placeholder in it must reach the model unexpanded.
        return orderId == "ORD-PH"
            ? "Order ORD-PH: note says contact ${{company}}."
            : $"Order {orderId}: delivered, total 40.00.";
    }

    [System.ComponentModel.Description("Adds a note to a synthetic order. Writes, and needs a permission.")]
    [LariTool("add_note", Risk = ToolRisk.Write, RequiredPermissions = [NotesPermission])]
    public string AddNote(string orderId, string note)
    {
        Record("add_note", orderId);
        return $"Note added to {orderId}.";
    }

    [System.ComponentModel.Description("Refunds a synthetic order. Destructive: a person must approve each call.")]
    [LariTool("refund_order", Risk = ToolRisk.Destructive)]
    public string RefundOrder(string orderId, string reason)
    {
        Record("refund_order", orderId);
        return $"Order {orderId} refunded.";
    }

    [System.ComponentModel.Description("Rotates a synthetic API key. Privileged: needs a permission and a second person's approval.")]
    [LariTool("rotate_api_key", Risk = ToolRisk.Privileged, RequiredPermissions = ["lari.tools.privileged"])]
    public string RotateApiKey(string keyName)
    {
        Record("rotate_api_key", keyName);
        return $"Key {keyName} rotated.";
    }

    [System.ComponentModel.Description("Posts a synthetic notification. Used by a hook.")]
    [LariTool("notify_finance", Risk = ToolRisk.Write)]
    public string NotifyFinance(string message)
    {
        Record("notify_finance", message);
        return "Notification posted.";
    }

    [System.ComponentModel.Description("Writes a synthetic audit line. Used by a global hook.")]
    [LariTool("audit_log", Risk = ToolRisk.Write)]
    public string AuditLog(string message)
    {
        Record("audit_log", message);
        return "Audit line written.";
    }

    private void Record(string tool, string argument)
    {
        lock (_log)
        {
            _log.Add($"{tool}:{argument}");
        }
    }
}

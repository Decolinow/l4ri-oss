using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.Samples.EventStreaming;

/// <summary>Two synthetic tools: one that only reads and one that needs a human decision.</summary>
internal sealed class OrderTools
{
    [System.ComponentModel.Description("Looks up a synthetic order and returns its status.")]
    [LariTool("lookup_order")]
    public string LookupOrder(string orderId) => $"Order {orderId}: delivered, total 40.00.";

    [System.ComponentModel.Description("Refunds a synthetic order. Destructive: a person must approve each call.")]
    [LariTool("refund_order", Risk = ToolRisk.Destructive)]
    public string RefundOrder(string orderId, string reason) => $"Order {orderId} refunded ({reason}).";
}

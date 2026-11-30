using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.Samples.AgentTeam;

/// <summary>The synthetic tools of the specialists. They only record that they ran.</summary>
public sealed class TeamTools
{
    private readonly List<string> _log = [];

    /// <summary>What ran, in order, as <c>tool:argument</c>.</summary>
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

    [System.ComponentModel.Description("Returns the status of a synthetic invoice.")]
    [LariTool("get_invoice", Risk = ToolRisk.ReadOnly)]
    public string GetInvoice(string invoiceId) => Record("get_invoice", invoiceId, $"Invoice {invoiceId}: paid, total 40.00.");

    [System.ComponentModel.Description("Issues a credit on a synthetic invoice. Offered only after the refund policy skill is read.")]
    [LariTool("issue_credit", Risk = ToolRisk.Write)]
    public string IssueCredit(string invoiceId, string amount) => Record("issue_credit", invoiceId, $"Credit of {amount} issued on {invoiceId}.");

    [System.ComponentModel.Description("Deletes a synthetic invoice. Needs the billing.admin permission.")]
    [LariTool("delete_invoice", Risk = ToolRisk.Write, RequiredPermissions = ["billing.admin"])]
    public string DeleteInvoice(string invoiceId) => Record("delete_invoice", invoiceId, $"Invoice {invoiceId} deleted.");

    [System.ComponentModel.Description("Returns the status of a synthetic parcel.")]
    [LariTool("track_parcel", Risk = ToolRisk.ReadOnly)]
    public string TrackParcel(string parcelId) => Record("track_parcel", parcelId, $"Parcel {parcelId}: in transit.");

    [System.ComponentModel.Description("Labels a synthetic request as billing or shipping.")]
    [LariTool("classify_request", Risk = ToolRisk.ReadOnly)]
    public string ClassifyRequest(string text) => Record("classify_request", "request", "billing and shipping");

    private string Record(string tool, string argument, string result)
    {
        lock (_log)
        {
            _log.Add($"{tool}:{argument}");
        }

        return result;
    }
}

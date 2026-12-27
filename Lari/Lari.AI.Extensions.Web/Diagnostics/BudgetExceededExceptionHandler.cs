using Lari.AI.Core.Shared.Errors;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Api;

/// <summary>
/// Maps a <see cref="LariException"/> of category <see cref="LariErrorCategory.BudgetExceeded"/> that a request lets escape
/// (for example a per-embedding token limit hit while a RAG document is ingested) to HTTP 402 Payment Required with a problem
/// document that carries a fixed message and a stable code (the exception text goes to the log), never the stack. The request itself is valid and retrying it
/// unchanged fails until the budget is raised or its period resets, so it is neither a 5xx fault nor a 429 to retry.
/// A <see cref="LariErrorCategory.ProviderQuotaExceeded"/> (the provider refused the call for the operator's own credits) is also a 402,
/// but with its own code <c>provider_credit_exhausted</c> and text, because no tenant budget change fixes it.
/// </summary>
public sealed class BudgetExceededExceptionHandler(
    ILogger<BudgetExceededExceptionHandler>? logger = null) : IExceptionHandler
{
    /// <summary>The fixed client text: a budget message can carry the provider's own text or the limits and usage of the tenant.</summary>
    public const string SafeDetail = "The budget for this request is exhausted.";

    /// <summary>The fixed client text when the model provider refused the call because its own credit is used up.</summary>
    public const string ProviderCreditDetail = "The model provider refused the request because its credit is exhausted. Contact the administrator.";

    /// <summary>
    /// Writes a <c>402</c> problem document for a <see cref="LariException"/> of category <see cref="LariErrorCategory.BudgetExceeded"/> or <see cref="LariErrorCategory.ProviderQuotaExceeded"/> and returns true; returns false for any other exception so the next handler runs. The body carries a fixed message (<see cref="SafeDetail"/> or <see cref="ProviderCreditDetail"/>) and <c>code</c> = <c>budget_exceeded</c> or <c>provider_credit_exhausted</c>; the exception text is only logged (warning) when a logger is supplied.
    /// </summary>
    /// <param name="httpContext">The failing request.</param>
    /// <param name="exception">The exception that escaped the request.</param>
    /// <param name="cancellationToken">Aborts writing the response.</param>
    /// <returns>True when the exception was handled and the response written.</returns>
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is not LariException { Category: LariErrorCategory.BudgetExceeded or LariErrorCategory.ProviderQuotaExceeded } ex)
        {
            return false;
        }

        var providerCredit = ex.Category == LariErrorCategory.ProviderQuotaExceeded;
        // The detail stays in the log; the client gets a fixed message.
        logger?.LogWarning("Request refused for {Kind}: {Detail}", providerCredit ? "provider credit" : "budget", ex.Message);
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status402PaymentRequired,
            Title = providerCredit ? "Provider Credit Exhausted" : "Budget Exceeded",
            Detail = providerCredit ? ProviderCreditDetail : SafeDetail,
            Extensions = { ["code"] = providerCredit ? "provider_credit_exhausted" : "budget_exceeded" }
        };

        httpContext.Response.StatusCode = StatusCodes.Status402PaymentRequired;
        Lari.AI.Extensions.Web.Localization.PortugueseErrorCatalog.LocalizeFor(httpContext, problem);
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }
}

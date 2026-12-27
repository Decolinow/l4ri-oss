using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lari.AI.Extensions.Web.Localization;

/// <summary>
/// For a request that prefers Portuguese (<c>Accept-Language</c>), translates the client errors (400 to 499) of every controller of the
/// host: problem documents, validation errors and the <c>message</c> / <c>error</c> of plain bodies. It runs after the host's own result
/// filters, so a text a host already wrote in Portuguese is kept. Codes and statuses never change; a message without a translation gets
/// the generic text of its status and keeps the original in <c>originalMessage</c>.
/// </summary>
internal sealed class PortugueseErrorFilter : IAlwaysRunResultFilter, IOrderedFilter
{
    // Refusals whose code says more than the text of their status.
    private static readonly Dictionary<string, string> CodeMessages = new(StringComparer.Ordinal)
    {
        ["guardrail_blocked"] = "A mensagem foi bloqueada por uma verificação de segurança.",
        ["budget_exceeded"] = "O limite de gasto não é suficiente para este pedido. Reduza o pedido ou aumente o limite.",
    };

    public int Order => 1000;

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { Value: { } value } result)
        {
            return;
        }

        var status = result.StatusCode ?? context.HttpContext.Response.StatusCode;
        if (status is < 400 or >= 500 || !PortugueseErrorCatalog.PrefersPortuguese(context.HttpContext.Request))
        {
            return;
        }

        switch (value)
        {
            case ValidationProblemDetails validation:
                foreach (var field in validation.Errors.Keys.ToList())
                {
                    validation.Errors[field] = validation.Errors[field]
                        .Select(message => PortugueseErrorCatalog.Translate(message)
                            ?? (PortugueseErrorCatalog.ReadsAsEnglish(message) ? "Valor inválido." : message))
                        .ToArray();
                }

                PortugueseErrorCatalog.Localize(validation, status);
                break;
            case ProblemDetails problem:
                PortugueseErrorCatalog.Localize(problem, status);
                break;
            case string text:
                result.Value = PortugueseErrorCatalog.Translate(text)
                    ?? (PortugueseErrorCatalog.ReadsAsEnglish(text) ? PortugueseErrorCatalog.Generic(status) : text);
                break;
            default:
                if (Body(value) is { } body && Localize(body, status))
                {
                    result.Value = body;
                    result.DeclaredType = null;
                }

                break;
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    // A copy of a plain error body (a dictionary or an anonymous object), keyed as it goes on the wire.
    private static Dictionary<string, object?>? Body(object value)
        => value switch
        {
            IReadOnlyDictionary<string, object?> dictionary => dictionary.ToDictionary(pair => pair.Key, pair => pair.Value),
            _ when value.GetType().Name.Contains("AnonymousType", StringComparison.Ordinal)
                => value.GetType().GetProperties().ToDictionary(
                    property => JsonNamingPolicy.CamelCase.ConvertName(property.Name),
                    property => property.GetValue(value)),
            _ => null,
        };

    // A one-word "error" is a code and stays.
    private static bool Localize(Dictionary<string, object?> body, int status)
    {
        var changed = false;
        foreach (var key in new[] { "message", "error" })
        {
            if (!body.TryGetValue(key, out var found) || found is not string text || !text.Contains(' ', StringComparison.Ordinal))
            {
                continue;
            }

            if (PortugueseErrorCatalog.Translate(text) is { } portuguese)
            {
                body[key] = portuguese;
                changed = true;
            }
            else if (PortugueseErrorCatalog.ReadsAsEnglish(text))
            {
                body[key] = body.TryGetValue("code", out var code) && code is string known && CodeMessages.TryGetValue(known, out var cause)
                    ? cause
                    : PortugueseErrorCatalog.Generic(status);
                body.TryAdd("originalMessage", text);
                changed = true;
            }
        }

        return changed;
    }
}

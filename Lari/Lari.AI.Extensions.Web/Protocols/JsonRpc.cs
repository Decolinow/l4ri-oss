using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Extensions.Web.Protocols;

/// <summary>The JSON-RPC 2.0 envelope both protocol endpoints use.</summary>
internal static class JsonRpc
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;

    public const int MaxBodyBytes = 256 * 1024;

    /// <summary>The body as one JSON value; null when it is not JSON.</summary>
    public static async Task<JsonElement?> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    /// <summary>The object member, or <c>default</c> (kind <c>Undefined</c>) when it is absent or not an object.</summary>
    public static JsonElement Object(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Object
                ? value
                : default;

    public static ContentResult Result(JsonNode? id, JsonNode result)
        => Envelope(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }, StatusCodes.Status200OK);

    public static ContentResult Error(
        JsonNode? id, int code, string message, JsonNode? data = null, int statusCode = StatusCodes.Status200OK)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null)
        {
            error["data"] = data;
        }

        return Envelope(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error }, statusCode);
    }

    /// <summary>The request id copied for the response: a string or a number; anything else is no id.</summary>
    public static JsonNode? Id(JsonElement request)
        => request.ValueKind == JsonValueKind.Object
            && request.TryGetProperty("id", out var id)
            && id.ValueKind is JsonValueKind.String or JsonValueKind.Number
                ? JsonNode.Parse(id.GetRawText())
                : null;

    private static ContentResult Envelope(JsonObject body, int statusCode)
        => new() { Content = body.ToJsonString(), ContentType = "application/json", StatusCode = statusCode };
}

using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Application;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace Lari.AI.Api.Security;

/// <summary>
/// The one place that shapes the answers of the access endpoints: a refusal of <see cref="AccessProfileService"/> as
/// <c>{ message, code, ...details }</c> and an access profile as the JSON the console reads.
/// </summary>
public static class AccessResponses
{
    private static readonly JsonSerializerOptions Plain = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new ProfileWireConverter() }
    };

    /// <summary>A refusal as an HTTP answer: the failure's status and <c>{ "message", "code" }</c> plus the properties of its details.</summary>
    public static IActionResult ToActionResult(AccessFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var body = new Dictionary<string, object?>
        {
            ["message"] = failure.Message,
            ["code"] = failure.Code
        };
        if (failure.Details is not null)
        {
            var element = JsonSerializer.SerializeToElement(failure.Details, Web);
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    body.TryAdd(property.Name, property.Value);
                }
            }
        }

        return new ObjectResult(body) { StatusCode = failure.Status };
    }

    /// <summary>A plain <c>400</c> with a stable code, for refusals that do not come from the service.</summary>
    public static IActionResult BadRequest(string code, string message, object? details = null)
        => ToActionResult(new AccessFailure(StatusCodes.Status400BadRequest, code, message, details));

    /// <summary>The <c>403 permission_required</c> answer of an inline check (the same body the policy result handler writes).</summary>
    public static IActionResult PermissionRequired(string permission, string? because = null)
        => new ObjectResult(new
        {
            message = $"This action requires the permission '{permission}'." + (because is null ? string.Empty : " " + because),
            code = "permission_required",
            permission
        })
        {
            StatusCode = StatusCodes.Status403Forbidden
        };

    /// <summary>
    /// The wire shape of a profile (the same one the console reads in the list, the single answer and a <c>version_conflict</c> body).
    /// <paramref name="userCount"/> is omitted when not known (create, update); a built-in profile has no creation or update stamps.
    /// </summary>
    public static Dictionary<string, object?> ToResponse(AccessProfile profile, int? userCount = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["id"] = profile.Id,
            ["name"] = profile.Name,
            ["description"] = profile.Description,
            ["builtIn"] = profile.BuiltIn,
            ["permissions"] = profile.Permissions,
            ["version"] = profile.Version
        };
        if (userCount is not null)
        {
            body["userCount"] = userCount;
        }

        if (!profile.BuiltIn)
        {
            body["createdAt"] = profile.CreatedAt;
            body["createdBy"] = profile.CreatedBy;
            body["updatedAt"] = profile.UpdatedAt;
            body["updatedBy"] = profile.UpdatedBy;
        }

        return body;
    }

    /// <summary>Writes an <see cref="AccessProfile"/> found in a failure's details (<c>{ current: profile }</c>) in the wire shape, never the record.</summary>
    private sealed class ProfileWireConverter : System.Text.Json.Serialization.JsonConverter<AccessProfile>
    {
        public override AccessProfile Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, AccessProfile value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, ToResponse(value), Plain);
    }
}

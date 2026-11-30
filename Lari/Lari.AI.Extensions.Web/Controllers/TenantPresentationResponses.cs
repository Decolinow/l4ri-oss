using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Shapes the tenant presentation settings for HTTP responses: the admin
/// read/write body, the validation problem, and the profile enrichment that
/// gives every signed-in client the effective locale, currency and time zone.
/// </summary>
internal static class TenantPresentationResponses
{
    public static object ToResponse(TenantPresentationSettings presentation) => new
    {
        locale = presentation.Locale,
        currency = presentation.Currency,
        timeZone = presentation.TimeZone
    };

    public static ObjectResult InvalidPresentation(string detail)
    {
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "Invalid presentation settings",
            Detail = detail
        };
        problem.Extensions["message"] = detail;
        return new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status400BadRequest,
            ContentTypes = { "application/problem+json" }
        };
    }

    public static UserAccessProfile WithPresentation(
        this UserAccessProfile profile,
        TenantPresentationSettings presentation)
        => profile with
        {
            Locale = presentation.Locale,
            Currency = presentation.Currency,
            TimeZone = presentation.TimeZone
        };

    public static async ValueTask<UserAccessProfile> WithTenantPresentationAsync(
        this UserAccessProfile profile,
        ISystemSettingsStore settings,
        CancellationToken cancellationToken)
        => profile.WithPresentation(
            (await settings.GetAsync(profile.TenantId, cancellationToken)).Presentation);

    public static async ValueTask<AuthenticationResult> WithTenantPresentationAsync(
        this AuthenticationResult result,
        ISystemSettingsStore settings,
        CancellationToken cancellationToken)
        => result with
        {
            Profile = await result.Profile.WithTenantPresentationAsync(settings, cancellationToken)
        };
}

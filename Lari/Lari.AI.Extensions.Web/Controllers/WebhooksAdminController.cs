using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Webhooks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>Body of <c>POST api/admin/webhooks</c>.</summary>
/// <param name="Url">The https address that receives the notices.</param>
/// <param name="EventTypes">Event types: a name, a <c>prefix.*</c> or <c>*</c>.</param>
/// <param name="Description">An optional note, at most 200 characters.</param>
public sealed record CreateWebhookRequest(string? Url, IReadOnlyList<string>? EventTypes, string? Description = null);

/// <summary>Body of <c>PATCH api/admin/webhooks/{id}</c>; a field left out is kept.</summary>
public sealed record UpdateWebhookRequest(string? Url = null, IReadOnlyList<string>? EventTypes = null, bool? Enabled = null, string? Description = null);

/// <summary>A webhook subscription as the API shows it: never the secret, only its last four characters.</summary>
public sealed record WebhookView(
    Guid Id, string Url, IReadOnlyList<string> EventTypes, bool Enabled, string? Description, string SecretHint,
    DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset UpdatedAt)
{
    internal static WebhookView From(WebhookSubscription value) => new(
        value.Id, value.Url, value.EventTypes, value.Enabled, value.Description, value.SecretHint, value.CreatedAt, value.CreatedBy, value.UpdatedAt);
}

/// <summary>The answer to a created webhook or a rotated secret: the view and the secret, which is shown this once.</summary>
public sealed record WebhookSecretView(WebhookView Webhook, string Secret);

/// <summary>A delivery as the API lists it; <c>Payload</c> is set only on the single-delivery read.</summary>
public sealed record WebhookDeliveryView(
    Guid Id, Guid SubscriptionId, string EventId, string EventType, string Status, DateTimeOffset CreatedAt, DateTimeOffset? NextAttemptAt,
    int AttemptCount, DateTimeOffset? LastAttemptAt, int? LastStatusCode, string? LastError, Guid? ResendOf,
    IReadOnlyList<WebhookAttempt>? Attempts = null, string? Payload = null)
{
    internal static WebhookDeliveryView From(WebhookDelivery value, bool detail) => new(
        value.Id, value.SubscriptionId, value.EventId, value.EventType, value.Status.ToString(), value.CreatedAt,
        value.Status == WebhookDeliveryStatus.Pending ? value.NextAttemptAt : null,
        value.AttemptsMade, value.LastAttemptAt, value.LastStatusCode, value.LastError, value.ResendOf,
        detail ? value.Attempts : null, detail ? value.Payload : null);
}

/// <summary>
/// Outbound webhooks of the tenant: signed notices of framework events sent to an address the tenant owns. Needs <c>lari.integrations.manage</c>.
/// The address must be public https; the signing secret is returned once, when the webhook is created or its secret rotated.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.IntegrationsManage)]
[RequireTenantClaim]
[Route("api/admin/webhooks")]
public sealed class WebhooksAdminController : ControllerBase
{
    private readonly WebhookService _webhooks;

    /// <summary>Creates the controller.</summary>
    public WebhooksAdminController(WebhookService webhooks) => _webhooks = webhooks;

    /// <summary><c>GET api/admin/webhooks</c>. The webhooks of the tenant.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok((await _webhooks.ListAsync(TenantId, cancellationToken)).Select(WebhookView.From));

    /// <summary><c>GET api/admin/webhooks/{id}</c>. One webhook, or 404.</summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
        => await _webhooks.GetAsync(TenantId, id, cancellationToken) is { } value ? Ok(WebhookView.From(value)) : NotFound();

    /// <summary>
    /// <c>POST api/admin/webhooks</c>. Creates a webhook. Returns 201 with <c>{ webhook, secret }</c> (the secret is shown once, with
    /// <c>Cache-Control: no-store</c>), or 400 <c>{ message }</c> for an address that is not public https, bad event types or too many webhooks.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateWebhookRequest request, CancellationToken cancellationToken)
    {
        var result = await _webhooks.CreateAsync(TenantId, UserId, request.Url, request.EventTypes, request.Description, cancellationToken);
        if (result.Subscription is not { } value)
        {
            return BadRequest(new { message = result.Error });
        }

        Response.Headers.CacheControl = "no-store";
        return Created($"api/admin/webhooks/{value.Id}", new WebhookSecretView(WebhookView.From(value), result.Secret!));
    }

    /// <summary><c>PATCH api/admin/webhooks/{id}</c>. Changes the address, event types, enabled flag or note. Returns 200, 400 <c>{ message }</c> or 404.</summary>
    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateWebhookRequest request, CancellationToken cancellationToken)
    {
        var result = await _webhooks.UpdateAsync(TenantId, UserId, id, request.Url, request.EventTypes, request.Enabled, request.Description, cancellationToken);
        return result.NotFound ? NotFound()
            : result.Subscription is { } value ? Ok(WebhookView.From(value))
            : BadRequest(new { message = result.Error });
    }

    /// <summary><c>DELETE api/admin/webhooks/{id}</c>. Deletes the webhook and its delivery log. Returns 204 or 404.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        => await _webhooks.DeleteAsync(TenantId, UserId, id, cancellationToken) ? NoContent() : NotFound();

    /// <summary><c>POST api/admin/webhooks/{id}/rotate-secret</c>. Replaces the signing secret. Returns 200 with <c>{ webhook, secret }</c> or 404.</summary>
    [HttpPost("{id:guid}/rotate-secret")]
    public async Task<IActionResult> RotateSecret(Guid id, CancellationToken cancellationToken)
    {
        if (await _webhooks.RotateSecretAsync(TenantId, UserId, id, cancellationToken) is not { Subscription: { } value } result)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return Ok(new WebhookSecretView(WebhookView.From(value), result.Secret!));
    }

    /// <summary><c>POST api/admin/webhooks/{id}/test</c>. Queues a <c>webhook.test</c> event. Returns 202 with <c>{ deliveryId }</c> or 404.</summary>
    [HttpPost("{id:guid}/test")]
    public async Task<IActionResult> Test(Guid id, CancellationToken cancellationToken)
        => await _webhooks.SendTestAsync(TenantId, id, cancellationToken) is { } deliveryId ? Accepted(new { deliveryId }) : NotFound();

    /// <summary>
    /// <c>GET api/admin/webhooks/deliveries</c>. The delivery log of the tenant, newest first; filter with <c>subscriptionId</c>, <c>status</c>
    /// (<c>Pending</c>, <c>Succeeded</c>, <c>Failed</c>) and <c>limit</c> (1 to 200, default 50). 400 for an unknown status.
    /// </summary>
    [HttpGet("deliveries")]
    public async Task<IActionResult> ListDeliveries(
        [FromQuery] Guid? subscriptionId, [FromQuery] string? status, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        WebhookDeliveryStatus? parsed = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<WebhookDeliveryStatus>(status, ignoreCase: true, out var value) || !Enum.IsDefined(value))
            {
                return BadRequest(new { message = "status must be Pending, Succeeded or Failed." });
            }

            parsed = value;
        }

        return Ok((await _webhooks.ListDeliveriesAsync(TenantId, subscriptionId, parsed, limit, cancellationToken)).Select(item => WebhookDeliveryView.From(item, false)));
    }

    /// <summary><c>GET api/admin/webhooks/deliveries/{id}</c>. One delivery with its attempt log and body, or 404.</summary>
    [HttpGet("deliveries/{id:guid}")]
    public async Task<IActionResult> GetDelivery(Guid id, CancellationToken cancellationToken)
        => await _webhooks.GetDeliveryAsync(TenantId, id, cancellationToken) is { } value ? Ok(WebhookDeliveryView.From(value, true)) : NotFound();

    /// <summary>
    /// <c>POST api/admin/webhooks/deliveries/{id}/resend</c>. Queues the same event again for the same webhook, due at once, as a new delivery
    /// that points back at this one. Returns 202 with the new delivery, or 404.
    /// </summary>
    [HttpPost("deliveries/{id:guid}/resend")]
    public async Task<IActionResult> Resend(Guid id, CancellationToken cancellationToken)
        => await _webhooks.ResendAsync(TenantId, UserId, id, cancellationToken) is { } copy ? Accepted(WebhookDeliveryView.From(copy, false)) : NotFound();

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? throw new InvalidOperationException("The tenant claim is missing.");

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
}

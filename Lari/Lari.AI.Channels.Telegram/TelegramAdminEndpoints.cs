using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Telegram;

/// <summary>The body that saves a bot token. It holds a secret and is never printed.</summary>
public sealed record SetTelegramBotTokenRequest(string? Token)
{
    /// <inheritdoc />
    public override string ToString() => "SetTelegramBotTokenRequest { redacted }";
}

/// <summary>The bot token routes: the token is written and tested, never read back.</summary>
internal static class TelegramAdminEndpoints
{
    // The bot is one per installation: only its tenant sees or changes it.
    private static bool Serves(HttpContext context, TelegramOptions options)
        => context.User.FindFirstValue(LariClaimTypes.TenantId) == options.TenantId;

    public static async Task<IResult> GetAsync(
        HttpContext context, IOptions<TelegramOptions> options, TelegramBotCredential credential)
    {
        // "No content" lets the console leave the card out without a failed request.
        if (!Serves(context, options.Value))
        {
            return Results.NoContent();
        }

        await credential.RefreshAsync(context.RequestAborted);
        return Results.Ok(Shape(options.Value, credential));
    }

    public static async Task<IResult> PutAsync(
        HttpContext context, SetTelegramBotTokenRequest request, IOptions<TelegramOptions> options,
        TelegramBotCredential credential, TelegramBotApiClient client)
    {
        if (!Serves(context, options.Value))
        {
            return Results.NotFound();
        }

        if (!credential.CanStore)
        {
            return Results.Conflict(new { message = "This server cannot store secrets." });
        }

        if (!TelegramOptions.IsTokenShape(request.Token?.Trim()))
        {
            return Results.BadRequest(new { message = "Paste the token exactly as BotFather shows it: numbers, a colon, then letters and numbers." });
        }

        await DropWebhookAsync(options.Value, client, context.RequestAborted);
        await credential.SaveAsync(request.Token, context.RequestAborted);
        await AuditAsync(context, "The bot token was saved.");
        return Results.Ok(Shape(options.Value, credential));
    }

    public static async Task<IResult> DeleteAsync(
        HttpContext context, IOptions<TelegramOptions> options, TelegramBotCredential credential, TelegramBotApiClient client)
    {
        if (!Serves(context, options.Value))
        {
            return Results.NotFound();
        }

        if (!credential.CanStore)
        {
            return Results.Conflict(new { message = "This server cannot store secrets." });
        }

        await DropWebhookAsync(options.Value, client, context.RequestAborted);
        await credential.RemoveAsync(context.RequestAborted);
        await AuditAsync(context, "The bot token was removed.");
        return Results.Ok(Shape(options.Value, credential));
    }

    public static async Task<IResult> TestAsync(
        HttpContext context, IOptions<TelegramOptions> options, TelegramBotCredential credential, TelegramBotApiClient client)
    {
        if (!Serves(context, options.Value))
        {
            return Results.NotFound();
        }

        await credential.RefreshAsync(context.RequestAborted);
        if (!options.Value.IsOn)
        {
            return Results.Ok(new { ok = false, message = "Save the bot token first." });
        }

        try
        {
            var response = await client.CallAsync("getMe", new { }, 15, context.RequestAborted);
            var name = response.Ok && response.Result.ValueKind == JsonValueKind.Object
                && response.Result.TryGetProperty("username", out var user) ? user.GetString() : null;
            return Results.Ok(response.Ok
                ? new { ok = true, message = $"Telegram accepted the token of @{name}." }
                : new { ok = false, message = $"Telegram refused the token (status {response.StatusCode})." });
        }
        catch (HttpRequestException)
        {
            return Results.Ok(new { ok = false, message = "Telegram could not be reached." });
        }
    }

    private static object Shape(TelegramOptions options, TelegramBotCredential credential) => new
    {
        configured = options.IsOn,
        source = credential.Source.ToString().ToLowerInvariant(),
        botId = options.IsOn ? options.BotId : null,
        canSave = credential.CanStore
    };

    // The bot being replaced must stop calling this server, or its updates would be read as the new bot's.
    private static async Task DropWebhookAsync(TelegramOptions options, TelegramBotApiClient client, CancellationToken cancellationToken)
    {
        if (!options.IsOn || !options.UsesWebhook)
        {
            return;
        }

        try
        {
            await client.CallAsync("deleteWebhook", new { }, 15, cancellationToken);
        }
        catch (HttpRequestException)
        {
            // The old bot cannot be reached; the change goes on.
        }
    }

    private static async Task AuditAsync(HttpContext context, string detail)
    {
        if (context.RequestServices.GetService<ISecurityAuditStore>() is not { } audit)
        {
            return;
        }

        await audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(), context.User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty,
                context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown", TelegramBotCredential.SecretName,
                SecurityAuditAction.TelegramBotTokenChanged, detail, DateTimeOffset.UtcNow),
            CancellationToken.None);
    }
}

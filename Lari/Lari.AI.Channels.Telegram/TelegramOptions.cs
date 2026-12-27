using System.Text.RegularExpressions;

namespace Lari.AI.Channels.Telegram;

/// <summary>Settings of the Telegram channel. Off by default.</summary>
public sealed partial class TelegramOptions
{
    /// <summary>The master switch. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>The bot token BotFather gave. A secret: saved on screen or read from host configuration, never logged.</summary>
    public string? BotToken { get; set; }

    /// <summary>Public HTTPS address of the webhook endpoint. Empty (default) uses long polling.</summary>
    public string? WebhookUrl { get; set; }

    /// <summary>Secret Telegram must send back on every webhook call; required with <see cref="WebhookUrl"/>.</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>Tenant this bot serves. Default <c>default</c>.</summary>
    public string TenantId { get; set; } = "default";

    /// <summary>Agent that answers messages of linked senders. Empty: the bot only takes approval replies.</summary>
    public Guid? RouterAgentId { get; set; }

    /// <summary>Longest one agent run may take, in seconds. Default 60.</summary>
    public int AgentRunTimeoutSeconds { get; set; } = 60;

    /// <summary>How long one long-polling request waits for updates, in seconds. Default 25.</summary>
    public int PollingTimeoutSeconds { get; set; } = 25;

    /// <summary>Sent when a paused tool call cannot be approved by reply.</summary>
    public string ApprovalRequiredMessage { get; set; } = "Este pedido precisa de aprovação; aprove no console.";

    /// <summary>Sent when a run fails or takes too long.</summary>
    public string FailureMessage { get; set; } = "Não consegui concluir; confira no console.";

    /// <summary>Enabled with a token of the BotFather shape.</summary>
    public bool IsOn => Enabled && BotToken is { } token && TokenShape().IsMatch(token);

    /// <summary>The bot's public numeric id (the digits before the colon of the token): the channel account of sender links.</summary>
    public string BotId => IsOn ? BotToken![..BotToken!.IndexOf(':')] : string.Empty;

    /// <summary>True when a webhook address is configured, so long polling is not used.</summary>
    public bool UsesWebhook => !string.IsNullOrWhiteSpace(WebhookUrl);

    /// <summary>On, in webhook mode, with an HTTPS address and a secret Telegram accepts.</summary>
    public bool WebhookReady => IsOn && WebhookSecret is { } secret && SecretShape().IsMatch(secret)
        && Uri.TryCreate(WebhookUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps;

    /// <summary>True for a token of the BotFather shape.</summary>
    public static bool IsTokenShape(string? token) => token is not null && TokenShape().IsMatch(token);

    // The token goes into the request path: only this shape is accepted.
    [GeneratedRegex(@"^\d+:[A-Za-z0-9_-]+\z")]
    private static partial Regex TokenShape();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,256}\z")]
    private static partial Regex SecretShape();
}

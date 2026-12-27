using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Telegram;

/// <summary>Updates the webhook accepted, waiting to be processed. Bounded: a full queue makes Telegram deliver again.</summary>
public sealed class TelegramWebhookQueue
{
    private readonly Channel<JsonElement> _updates = Channel.CreateBounded<JsonElement>(1000);

    /// <summary>Adds an update; false when the queue is full.</summary>
    public bool TryAdd(JsonElement update) => _updates.Writer.TryWrite(update);

    /// <summary>The queued updates, as they arrive.</summary>
    public IAsyncEnumerable<JsonElement> ReadAllAsync(CancellationToken cancellationToken)
        => _updates.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>
/// Receives updates, one at a time: by long polling, or from the webhook queue when a webhook address is configured. Does
/// nothing while the channel is off. Starts again when the bot token changes. Long polling serves one instance only.
/// </summary>
public sealed class TelegramUpdateService(
    IServiceProvider services,
    IOptions<TelegramOptions> options,
    TelegramWebhookQueue queue,
    ILogger<TelegramUpdateService> logger,
    TelegramBotCredential credential) : BackgroundService
{
    private static readonly string[] AllowedUpdates = ["message", "callback_query"];
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TokenCheckInterval = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        var missingLogged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            // Taken before the read, so a change made meanwhile is not missed.
            var changed = credential.Changed;
            try
            {
                await credential.RefreshAsync(stoppingToken);
                changed = credential.Changed;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("The saved Telegram bot token could not be read ({Error}).", exception.GetType().Name);
            }

            using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, changed);
            try
            {
                if (!options.Value.IsOn)
                {
                    if (!missingLogged)
                    {
                        logger.LogWarning("Telegram is enabled without a valid bot token; the channel waits for one.");
                        missingLogged = true;
                    }

                    await Task.Delay(TokenCheckInterval, session.Token);
                    continue;
                }

                if (options.Value.UsesWebhook && !options.Value.WebhookReady)
                {
                    logger.LogError("Telegram needs an https WebhookUrl and a WebhookSecret; the channel stays off.");
                    return;
                }

                await RunAsync(session.Token, stoppingToken);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // The token changed: start again with the one in use.
            }
        }
    }

    // One bot: ends only by cancellation of the session. An update already received is finished with the host's token.
    private async Task RunAsync(CancellationToken session, CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var client = services.GetRequiredService<TelegramBotApiClient>();
        var processor = services.GetRequiredService<TelegramUpdateProcessor>();

        // Telegram holds the choice of transport: set it, or remove it, on every start.
        while (!await TryCallAsync(
            client,
            settings.UsesWebhook ? "setWebhook" : "deleteWebhook",
            settings.UsesWebhook
                ? new { url = settings.WebhookUrl, secret_token = settings.WebhookSecret, allowed_updates = AllowedUpdates }
                : (object)new { },
            session))
        {
            await Task.Delay(RetryDelay, session);
        }

        if (settings.UsesWebhook)
        {
            await foreach (var update in queue.ReadAllAsync(session))
            {
                await ProcessAsync(processor, update, stoppingToken);
            }

            return;
        }

        var wait = Math.Clamp(settings.PollingTimeoutSeconds, 1, 50);
        long offset = 0;
        while (!session.IsCancellationRequested)
        {
            try
            {
                var response = await client.CallAsync(
                    "getUpdates", new { offset, timeout = wait, allowed_updates = AllowedUpdates }, wait + 10, session);
                if (!response.Ok || response.Result.ValueKind != JsonValueKind.Array)
                {
                    logger.LogWarning("Telegram getUpdates failed with status {Status}.", response.StatusCode);
                    await Task.Delay(RetryDelay, session);
                    continue;
                }

                foreach (var update in response.Result.EnumerateArray())
                {
                    if (update.TryGetProperty("update_id", out var id) && id.TryGetInt64(out var updateId))
                    {
                        offset = updateId + 1;
                    }

                    await ProcessAsync(processor, update, stoppingToken);
                }
            }
            catch (HttpRequestException)
            {
                logger.LogWarning("Telegram could not be reached.");
                await Task.Delay(RetryDelay, session);
            }
        }

        session.ThrowIfCancellationRequested();
    }

    private async Task<bool> TryCallAsync(TelegramBotApiClient client, string method, object body, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.CallAsync(method, body, 15, cancellationToken);
            if (!response.Ok)
            {
                logger.LogError("Telegram {Method} failed with status {Status}.", method, response.StatusCode);
            }

            return response.Ok;
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Telegram could not be reached.");
            return false;
        }
    }

    // One bad update never stops the channel.
    private async Task ProcessAsync(TelegramUpdateProcessor processor, JsonElement update, CancellationToken cancellationToken)
    {
        try
        {
            await processor.ProcessAsync(update, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "A Telegram update could not be processed.");
        }
    }
}

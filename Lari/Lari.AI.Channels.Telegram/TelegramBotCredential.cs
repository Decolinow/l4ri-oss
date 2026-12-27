using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Telegram;

/// <summary>Where the bot token in use came from.</summary>
public enum TelegramTokenSource
{
    /// <summary>There is no token.</summary>
    None,

    /// <summary>Saved on screen, sealed in the secret store of the bot's tenant.</summary>
    Screen,

    /// <summary>Host configuration.</summary>
    Server
}

/// <summary>
/// The bot token in use: the one saved on screen, or else the one of the host configuration. It applies the token to
/// <see cref="TelegramOptions.BotToken"/> and signals the receiver when it changes. The token is never logged or returned.
/// </summary>
public sealed class TelegramBotCredential
{
    /// <summary>The name of the token in the secret store of <see cref="TelegramOptions.TenantId"/>.</summary>
    public const string SecretName = "telegram:bot-token";

    private readonly TelegramOptions _options;
    private readonly IServiceScopeFactory? _scopes;
    private readonly string? _serverToken;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource _changed = new();

    /// <summary>Keeps the token of the host configuration as the fallback.</summary>
    public TelegramBotCredential(IOptions<TelegramOptions> options, IServiceScopeFactory? scopes = null)
    {
        _options = options.Value;
        _scopes = scopes;
        _serverToken = _options.BotToken;
        Source = string.IsNullOrEmpty(_serverToken) ? TelegramTokenSource.None : TelegramTokenSource.Server;
    }

    /// <summary>Where the token in use came from, as of the last read.</summary>
    public TelegramTokenSource Source { get; private set; }

    /// <summary>Cancelled when the token in use changes. Read it again after each change.</summary>
    public CancellationToken Changed => _changed.Token;

    /// <summary>True when the host has a secret store and encryption, so a token can be saved.</summary>
    public bool CanStore
    {
        get
        {
            if (_scopes is null)
            {
                return false;
            }

            using var scope = _scopes.CreateScope();
            return scope.ServiceProvider.GetService<ISecretStore>() is not null
                && scope.ServiceProvider.GetService<ISecretEncryptionService>() is not null;
        }
    }

    /// <summary>Reads the saved token and applies the one in use.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string? stored = null;
            if (_scopes is not null)
            {
                using var scope = _scopes.CreateScope();
                if (scope.ServiceProvider.GetService<ISecretStore>() is { } secrets
                    && scope.ServiceProvider.GetService<ISecretEncryptionService>() is { } encryption
                    && await secrets.GetAsync(_options.TenantId, SecretName, cancellationToken) is { } record)
                {
                    stored = encryption.Decrypt(record.EncryptedValue, record.Iv);
                }
            }

            Apply(stored);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Saves a token of the BotFather shape and applies it; false when the shape is wrong.</summary>
    public async Task<bool> SaveAsync(string? token, CancellationToken cancellationToken)
    {
        var value = token?.Trim() ?? string.Empty;
        if (!TelegramOptions.IsTokenShape(value))
        {
            return false;
        }

        using (var scope = (_scopes ?? throw new InvalidOperationException("This server has no secret store.")).CreateScope())
        {
            var secrets = scope.ServiceProvider.GetRequiredService<ISecretStore>();
            var (encrypted, iv) = scope.ServiceProvider.GetRequiredService<ISecretEncryptionService>().Encrypt(value);
            var now = DateTimeOffset.UtcNow;
            var existing = await secrets.GetAsync(_options.TenantId, SecretName, cancellationToken);
            await secrets.UpsertAsync(
                new SecretRecord(_options.TenantId, SecretName, encrypted, iv, existing?.CreatedAt ?? now, now), cancellationToken);
        }

        await RefreshAsync(cancellationToken);
        return true;
    }

    /// <summary>Deletes the saved token; the host configuration applies again.</summary>
    public async Task RemoveAsync(CancellationToken cancellationToken)
    {
        using (var scope = (_scopes ?? throw new InvalidOperationException("This server has no secret store.")).CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISecretStore>()
                .DeleteAsync(_options.TenantId, SecretName, cancellationToken);
        }

        await RefreshAsync(cancellationToken);
    }

    private void Apply(string? stored)
    {
        var next = string.IsNullOrEmpty(stored) ? _serverToken : stored;
        Source = !string.IsNullOrEmpty(stored) ? TelegramTokenSource.Screen
            : string.IsNullOrEmpty(_serverToken) ? TelegramTokenSource.None
            : TelegramTokenSource.Server;
        if (string.Equals(next, _options.BotToken, StringComparison.Ordinal))
        {
            return;
        }

        _options.BotToken = next;
        Interlocked.Exchange(ref _changed, new CancellationTokenSource()).Cancel();
    }
}

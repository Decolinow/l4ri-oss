using Lari.AI.Channels.Telegram;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Telegram.Tests;

public sealed class TelegramBotCredentialTests
{
    private const string Server = "111:server-token";
    private const string Screen = "222:screen-token";

    [Fact]
    public async Task TheSavedTokenReplacesTheServerOneAndRemovingItBringsTheServerOneBack()
    {
        var options = new TelegramOptions { Enabled = true, BotToken = Server, TenantId = "home" };
        var secrets = new Secrets();
        var credential = Credential(options, secrets);
        var changed = credential.Changed;

        Assert.True(await credential.SaveAsync($" {Screen} ", TestContext.Current.CancellationToken));

        Assert.True(changed.IsCancellationRequested);
        Assert.Equal("222", options.BotId);
        Assert.Equal(TelegramTokenSource.Screen, credential.Source);
        var record = Assert.Single(secrets.Records.Values);
        Assert.Equal("home", record.TenantId);
        Assert.DoesNotContain(Screen, record.EncryptedValue);

        await credential.RemoveAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Server, options.BotToken);
        Assert.Equal(TelegramTokenSource.Server, credential.Source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123:abc/../getUpdates")]
    public async Task ATokenOfAnotherShapeIsNotSaved(string? token)
    {
        var secrets = new Secrets();

        Assert.False(await Credential(new TelegramOptions { Enabled = true }, secrets).SaveAsync(token, TestContext.Current.CancellationToken));
        Assert.Empty(secrets.Records);
    }

    [Fact]
    public void TheRequestBodyIsNeverPrinted()
        => Assert.DoesNotContain(Screen, new SetTelegramBotTokenRequest(Screen).ToString());

    private static TelegramBotCredential Credential(TelegramOptions options, Secrets secrets)
    {
        var services = new ServiceCollection()
            .AddSingleton<ISecretStore>(secrets)
            .AddSingleton<ISecretEncryptionService>(new Reversed())
            .BuildServiceProvider();
        return new TelegramBotCredential(Options.Create(options), services.GetRequiredService<IServiceScopeFactory>());
    }

    private sealed class Reversed : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (new string(plainText.Reverse().ToArray()), "iv");

        public string Decrypt(string encryptedValue, string iv) => new(encryptedValue.Reverse().ToArray());
    }

    private sealed class Secrets : ISecretStore
    {
        public Dictionary<(string, string), SecretRecord> Records { get; } = [];

        public ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Records.GetValueOrDefault((tenantId, key)));

        public ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<SecretRecord>>(Records.Values.ToList());

        public ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default)
        {
            Records[(secret.TenantId, secret.Key)] = secret;
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Records.Remove((tenantId, key)));
    }
}

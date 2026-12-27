using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Webhooks;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Runtime.Secrets.Recryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Secrets;

/// <summary>The re-encryption of every stored secret after a key rotation: what it covers, that it can be repeated, and when it says a retired key can go.</summary>
public sealed class SecretRecryptionServiceTests
{
    private const string OldKey = "the-retired-encryption-key-of-enough-length-111";
    private const string NewKey = "the-current-encryption-key-of-enough-length-222";
    private const string LostKey = "a-key-that-was-never-listed-anywhere-of-length-333";
    private const string Tenant = "t1";

    private static AesEncryptionService Aes(string key, string? previous = null)
        => new(new ConfigurationBuilder().AddInMemoryCollection(
            [new("LARI_ENCRYPTION_KEY", key), new("LARI_ENCRYPTION_PREVIOUS_KEYS", previous)]).Build());

    /// <summary>A host after a rotation: the stores hold values written under the old key, the host runs the new key and lists the old one.</summary>
    private sealed class Rotated
    {
        public Rotated(Action<ServiceCollection>? configure = null)
        {
            OldWriter = Aes(OldKey);
            Current = Aes(NewKey, OldKey);
            var services = new ServiceCollection();
            services.AddLariInMemoryCorePersistenceStores();
            services.AddSingleton<ISecretStore, InMemorySecretStore>();
            services.AddSingleton<IWebhookStore, Lari.AI.Runtime.Webhooks.InMemoryWebhookStore>();
            services.AddSingleton<IBackgroundActionStore, Lari.AI.Runtime.BackgroundActions.InMemoryBackgroundActionStore>();
            services.AddSingleton<IGenerationJobLedger, Lari.AI.Runtime.Billing.Infrastructure.InMemory.InMemoryGenerationJobLedger>();
            services.AddSingleton<IModuleRegistry>(new Lari.AI.Runtime.Modules.Infrastructure.InMemory.InMemoryModuleRegistry(
                [new ModuleDescriptor("mailer", ModuleCategory.ModelProvider, "Mailer")]));
            services.AddSingleton<ISecretEncryptionService>(Current);
            configure?.Invoke(services);
            services.AddSingleton<SecretRecryptionService>();
            Provider = services.BuildServiceProvider();
            Provider.GetRequiredService<ITenantStore>().CreateAsync(new Tenant(Tenant, Tenant, TenantStatus.Active, true, Now, Now)).AsTask().GetAwaiter().GetResult();
        }

        public AesEncryptionService OldWriter { get; }

        public AesEncryptionService Current { get; }

        public ServiceProvider Provider { get; }

        public SecretRecryptionService Service => Provider.GetRequiredService<SecretRecryptionService>();

        public async Task SeedAsync(ISecretEncryptionService writer)
        {
            var (secretCipher, secretIv) = writer.Encrypt("provider-key");
            await Provider.GetRequiredService<ISecretStore>().UpsertAsync(new SecretRecord(Tenant, "openai", secretCipher, secretIv, Now, Now));

            var (moduleCipher, moduleIv) = writer.Encrypt("smtp-password");
            await Provider.GetRequiredService<IModuleConfigStore>().UpsertAsync(
                new ModuleConfigValue(Tenant, "mailer", "password", moduleIv + "." + moduleCipher, true, Now, "system"));
            await Provider.GetRequiredService<IModuleConfigStore>().UpsertAsync(
                new ModuleConfigValue(Tenant, "mailer", "host", "smtp.example.test", false, Now, "system"));

            var (mfaCipher, mfaIv) = writer.Encrypt("JBSWY3DPEHPK3PXP");
            var (pendingCipher, pendingIv) = writer.Encrypt("PENDINGSECRET");
            var profile = new UserAccessProfile("u1", Tenant, "u1@example.test", "U1", [], [], true, Now, Now);
            await Provider.GetRequiredService<IUserAccessStore>().UpsertAsync(new UserAccessAccount(profile, "hash", "salt", 1)
            {
                MfaSecret = new EncryptedValue(mfaCipher, mfaIv),
                PendingMfaSecret = new EncryptedValue(pendingCipher, pendingIv),
                MfaEnabled = true
            });

            var (hookCipher, hookIv) = writer.Encrypt("whsec_abc");
            await Provider.GetRequiredService<IWebhookStore>().UpsertSubscriptionAsync(new WebhookSubscription(
                Guid.NewGuid(), Tenant, "https://example.test/hook", ["run.completed"], hookCipher, hookIv, "abc", true, null, Now, "u1", Now));

            var (argsCipher, argsIv) = writer.Encrypt("{\"to\":\"a@b.test\"}");
            await Provider.GetRequiredService<IBackgroundActionStore>().CreateIfAbsentAsync(
                new BackgroundAction("a1", Tenant, "u1", Guid.NewGuid(), Guid.NewGuid(), "c1", "send_mail", ToolRisk.ReadOnly,
                    BackgroundActionStatus.PendingApproval, Now, Now.AddHours(1), "k1")
                { ProtectedArguments = argsCipher, ArgumentsIv = argsIv });

            var (dataCipher, dataIv) = writer.Encrypt("{\"url\":\"https://signed.example.test/x\"}");
            await Provider.GetRequiredService<IGenerationJobLedger>().RegisterAsync(
                new GenerationJobRecord(Tenant, "provider", "req-1", "video", null, null, Now, ProtectedProviderData: dataCipher, ProviderDataIv: dataIv, ExpiresAt: Now.AddDays(1)));
        }

        /// <summary>Every stored value read with a service that has only the new key.</summary>
        public async Task<string[]> ReadWithOnlyTheNewKeyAsync()
        {
            var only = Aes(NewKey);
            var secret = (await Provider.GetRequiredService<ISecretStore>().GetAsync(Tenant, "openai"))!;
            var module = (await Provider.GetRequiredService<IModuleConfigStore>().GetAsync(Tenant, "mailer", "password"))!;
            var split = module.Value.IndexOf('.', StringComparison.Ordinal);
            var account = (await Provider.GetRequiredService<IUserAccessStore>().GetByIdAsync(Tenant, "u1"))!;
            var hook = (await Provider.GetRequiredService<IWebhookStore>().ListSubscriptionsAsync(Tenant)).Single();
            var action = (await Provider.GetRequiredService<IBackgroundActionStore>().GetAsync(Tenant, "a1"))!;
            var job = (await Provider.GetRequiredService<IGenerationJobLedger>().GetAsync(Tenant, "provider", "req-1"))!;
            return
            [
                only.Decrypt(secret.EncryptedValue, secret.Iv),
                only.Decrypt(module.Value[(split + 1)..], module.Value[..split]),
                only.Decrypt(account.MfaSecret!.CipherText, account.MfaSecret.Iv),
                only.Decrypt(account.PendingMfaSecret!.CipherText, account.PendingMfaSecret.Iv),
                only.Decrypt(hook.EncryptedSecret, hook.SecretIv),
                only.Decrypt(action.ProtectedArguments!, action.ArgumentsIv!),
                only.Decrypt(job.ProtectedProviderData!, job.ProviderDataIv!)
            ];
        }
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task ADryRunCountsWhatDependsOnTheRetiredKey_AndWritesNothing()
    {
        var host = new Rotated();
        await host.SeedAsync(host.OldWriter);

        var report = await host.Service.RunAsync(dryRun: true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RecryptionRunState.Completed, report.State);
        Assert.Equal(host.Current.CurrentKeyId, report.CurrentKeyId);
        Assert.Equal(
            ["secrets", "module-secrets", "mfa", "webhooks", "background-actions", "generation-jobs"],
            report.Sources.Select(source => source.Source));
        Assert.Equal([1L, 1L, 2L, 1L, 1L, 1L], report.Sources.Select(source => source.WouldRewrite));
        Assert.Equal(7, report.RemainingUnderOldKeys);
        Assert.False(report.CanRemovePreviousKeys);
        Assert.All(report.Sources, source => Assert.Equal(0, source.Rewritten));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => Aes(NewKey).Decrypt(
            host.Provider.GetRequiredService<ISecretStore>().GetAsync(Tenant, "openai", TestContext.Current.CancellationToken).AsTask().Result!.EncryptedValue,
            host.Provider.GetRequiredService<ISecretStore>().GetAsync(Tenant, "openai", TestContext.Current.CancellationToken).AsTask().Result!.Iv));
    }

    [Fact]
    public async Task ARunRewritesEveryStore_SoTheNewKeyAloneReadsThem_AndSaysThePreviousKeyCanGo()
    {
        var host = new Rotated();
        await host.SeedAsync(host.OldWriter);

        var report = await host.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RecryptionRunState.Completed, report.State);
        Assert.Equal([1L, 1L, 2L, 1L, 1L, 1L], report.Sources.Select(source => source.Rewritten));
        Assert.Equal(0, report.RemainingUnderOldKeys);
        Assert.True(report.CanRemovePreviousKeys);
        Assert.Equal(
            ["provider-key", "smtp-password", "JBSWY3DPEHPK3PXP", "PENDINGSECRET", "whsec_abc", "{\"to\":\"a@b.test\"}", "{\"url\":\"https://signed.example.test/x\"}"],
            await host.ReadWithOnlyTheNewKeyAsync());
        // The plain module parameter is not a secret and is left as it was.
        Assert.Equal("smtp.example.test", (await host.Provider.GetRequiredService<IModuleConfigStore>().GetAsync(Tenant, "mailer", "host", TestContext.Current.CancellationToken))!.Value);
    }

    [Fact]
    public async Task ARepeatedRunFindsEverythingCurrent_AndRewritesNothing()
    {
        var host = new Rotated();
        await host.SeedAsync(host.OldWriter);
        await host.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);

        var again = await host.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(again.Sources, source => Assert.Equal(0, source.Rewritten));
        Assert.Equal(7, again.Sources.Sum(source => source.AlreadyCurrent));
        Assert.True(again.CanRemovePreviousKeys);
    }

    [Fact]
    public async Task AValueNoConfiguredKeyOpens_IsReported_AndKeepsThePreviousKeyInPlace()
    {
        var host = new Rotated();
        await host.SeedAsync(host.OldWriter);
        var (cipher, iv) = Aes(LostKey).Encrypt("lost");
        await host.Provider.GetRequiredService<ISecretStore>().UpsertAsync(new SecretRecord(Tenant, "lost", cipher, iv, Now, Now), TestContext.Current.CancellationToken);

        var report = await host.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);

        var secrets = report.Sources.Single(source => source.Source == "secrets");
        Assert.Equal(1, secrets.Unreadable);
        Assert.Equal(1, secrets.Rewritten);
        Assert.Equal(1, report.RemainingUnderOldKeys);
        Assert.False(report.CanRemovePreviousKeys);
    }

    [Fact]
    public async Task AValueThatChangesWhileTheStoreIsRead_IsLeftForTheNextRun()
    {
        var racing = new Rotated(services => services.AddSingleton<ISecretStore>(provider => new ChangingSecretStore(Aes(OldKey))));
        await racing.SeedAsync(racing.OldWriter);

        var first = await racing.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, first.Sources.Single(source => source.Source == "secrets").Skipped);
        Assert.False(first.CanRemovePreviousKeys);

        var second = await racing.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, second.Sources.Single(source => source.Source == "secrets").Skipped);
        Assert.True(second.CanRemovePreviousKeys);
    }

    [Fact]
    public async Task OnlyOneRunGoesOnAtATime_AndItsProgressCanBeRead()
    {
        var gate = new GatedSecretStore();
        var host = new Rotated(services => services.AddSingleton<ISecretStore>(gate));
        await host.SeedAsync(host.OldWriter);

        var started = host.Service.Start(dryRun: false, out var first);
        var second = host.Service.Start(dryRun: false, out var secondStarted);

        Assert.True(first);
        Assert.False(secondStarted);
        Assert.Equal(started.RunId, second.RunId);
        Assert.Equal(RecryptionRunState.Running, host.Service.GetLatest()!.State);

        gate.Release();
        var finished = await WaitForAsync(host.Service);
        Assert.Equal(RecryptionRunState.Completed, finished.State);
        Assert.True(finished.CanRemovePreviousKeys);
        Assert.NotNull(finished.FinishedAt);
    }

    [Fact]
    public async Task AHostWhoseEncryptionDoesNotNameKeys_FailsTheRunWithAMessage()
    {
        var host = new Rotated(services => services.AddSingleton<ISecretEncryptionService>(new PlainEncryption()));

        var report = await host.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RecryptionRunState.Failed, report.State);
        Assert.False(host.Service.IsSupported);
        Assert.Contains("name its keys", report.Error);
        Assert.False(report.CanRemovePreviousKeys);
    }

    [Fact]
    public async Task AStoreThatFails_IsReportedAndTheOthersStillRun()
    {
        var host = new Rotated(services => services.AddSingleton<ISecretStore>(new ThrowingSecretStore()));
        await host.SeedAsync(host.OldWriter);

        var report = await host.Service.RunAsync(dryRun: false, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RecryptionRunState.Completed, report.State);
        Assert.Contains("boom", report.Sources.Single(source => source.Source == "secrets").Error);
        Assert.Equal(1, report.Sources.Single(source => source.Source == "webhooks").Rewritten);
        Assert.False(report.CanRemovePreviousKeys);
    }

    private static async Task<RecryptionRunReport> WaitForAsync(SecretRecryptionService service)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (service.GetLatest() is { State: not RecryptionRunState.Running } report)
            {
                return report;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The run did not finish.");
    }

    private sealed class PlainEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (plainText, "iv");

        public string Decrypt(string encryptedValue, string iv) => encryptedValue;
    }

    private sealed class ThrowingSecretStore : ISecretStore
    {
        private readonly InMemorySecretStore _inner = new();

        public ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default) => _inner.GetAsync(tenantId, key, cancellationToken);

        public ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("boom");

        public ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default) => _inner.UpsertAsync(secret, cancellationToken);

        public ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(tenantId, key, cancellationToken);
    }

    /// <summary>Lists a record, then (once) replaces it with another value written under the old key, as a concurrent save would.</summary>
    private sealed class ChangingSecretStore(AesEncryptionService oldWriter) : ISecretStore
    {
        private readonly InMemorySecretStore _inner = new();
        private bool _changed;

        public ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default) => _inner.GetAsync(tenantId, key, cancellationToken);

        public async ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            var listed = await _inner.ListAsync(tenantId, cancellationToken);
            if (!_changed && listed.Count > 0)
            {
                _changed = true;
                var (cipher, iv) = oldWriter.Encrypt("saved meanwhile");
                await _inner.UpsertAsync(listed[0] with { EncryptedValue = cipher, Iv = iv }, cancellationToken);
            }

            return listed;
        }

        public ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default) => _inner.UpsertAsync(secret, cancellationToken);

        public ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(tenantId, key, cancellationToken);
    }

    /// <summary>Holds the first listing until released, so a run can be observed while it goes on.</summary>
    private sealed class GatedSecretStore : ISecretStore
    {
        private readonly InMemorySecretStore _inner = new();
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult();

        public ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default) => _inner.GetAsync(tenantId, key, cancellationToken);

        public async ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            await _gate.Task.WaitAsync(cancellationToken);
            return await _inner.ListAsync(tenantId, cancellationToken);
        }

        public ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default) => _inner.UpsertAsync(secret, cancellationToken);

        public ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(tenantId, key, cancellationToken);
    }
}

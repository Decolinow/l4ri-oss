using Lari.AI.Core.Modules.Domain;
using Lari.AI.Data.Streaming;
using Lari.AI.Runtime.DependencyInjection;
using Lari.AI.Runtime.Hosting;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.MultiTenantHost;

/// <summary>
/// A second storage provider next to <c>storage-local</c>, so a tenant can prefer it and the resolved provider can differ
/// between tenants on one host. It keeps objects in memory and is for the sample only.
/// </summary>
public sealed class MemorySampleStorage : IObjectStorage
{
    /// <summary>The module and provider name.</summary>
    public const string Name = "storage-memory-sample";

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StoredObject> _objects = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public string ProviderName => Name;

    /// <inheritdoc />
    public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        _objects[obj.Key] = obj;
        return Task.FromResult(obj.Key);
    }

    /// <inheritdoc />
    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.GetValueOrDefault(key));

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.TryRemove(key, out _));

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.ContainsKey(key));

    /// <inheritdoc />
    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyCollection<string>>(
            _objects.Keys.Where(key => prefix is null || key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray());
}

/// <summary>The multi-tenant sample host: composition of the generic web API, tenants, modules, secrets, storage and budgets.</summary>
public static class MultiTenantSampleHost
{
    /// <summary>The module id of the scripted chat client; modules start disabled for every tenant.</summary>
    public const string ScriptedModule = "sample-scripted";

    /// <summary>The chat client name an agent uses to reach the scripted client (the same as the module id).</summary>
    public const string ScriptedClientName = ScriptedModule;

    /// <summary>Name of the settings key that holds the encryption key, as in the reference host.</summary>
    public const string EncryptionKeyName = "LARI_ENCRYPTION_KEY";

    /// <summary>The first tenant, the only one the bootstrap allowlist accepts.</summary>
    public const string FirstTenant = "tenant-red";

    /// <summary>The model: replies with a fixed prefix and the user's text, so a run is deterministic and has usage.</summary>
    public static ScriptedChatClient CreateModel()
    {
        var model = new ScriptedChatClient("sample-scripted-model");
        model.WhenRequest(request => ScriptStep.Text($"Echo: {request.LastUserText}"));
        return model;
    }

    /// <summary>
    /// Builds the host. It refuses to start without an encryption key of at least 32 characters (set
    /// <c>LARI_ENCRYPTION_KEY</c>), like the reference host.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="configure">Optional changes to the builder before the composition (tests set their own configuration).</param>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);

        if (string.IsNullOrWhiteSpace(builder.Configuration["Authentication:TenantBootstrapAllowlist"]))
        {
            builder.Configuration["Authentication:TenantBootstrapAllowlist"] = FirstTenant;
        }

        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

        var workspace = builder.Configuration["Agent:WorkspaceDirectory"]
            ?? Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N"));
        if (string.IsNullOrWhiteSpace(builder.Configuration["Modules:storage:local:RootPath"]))
        {
            builder.Configuration["Modules:storage:local:RootPath"] = Path.Combine(workspace, "storage");
        }

        var sample = new SampleOptions
        {
            ChatClient = CreateModel(),
            ChatClientName = ScriptedClientName,
            WorkspaceDirectory = workspace
        };

        // The same composition as the reference host (Lari/Lari.AI.Api/Program.cs): the generic web API, authentication,
        // authorization and rate limiting, in-memory stores, local storage.
        builder.Services.AddLariWebApi().AddControllersAsServices();
        builder.Services.AddLariSystemStatus(builder.Configuration);
        builder.Services.AddLariWeb();
        builder.Services.AddLariCoreAuthentication(builder.Configuration);
        builder.Services.AddLariCoreAuthorization();
        builder.Services.AddLariCoreRateLimiting();
        // The encryption key comes from the host configuration only (there is no default); the shared sample composition
        // would otherwise generate a throwaway one.
        builder.Services.AddSingleton<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>(provider =>
            new Lari.AI.Runtime.Secrets.Infrastructure.AesEncryptionService(provider.GetRequiredService<IConfiguration>()));
        builder.Services.AddLariSampleHost(sample);
        // Off until Lari:Guardrails:Mode is set; without it a configured mode would be ignored.
        builder.Services.AddLariGuardrails(builder.Configuration);
        // The events route reads the durable history, which this registration fills from the run event bus.
        builder.Services.AddLariPersistentRunEventHistoryStreaming();
        // Personal access tokens (api/me/tokens) and outbound webhooks (api/admin/webhooks): their controllers come with the web API.
        builder.Services.AddLariPersonalAccessTokens();
        builder.Services.AddLariWebhooks(builder.Configuration);
        builder.Services.AddLariStorageLocal(builder.Configuration);

        // Module descriptors: the scripted chat client, with one secret parameter, and a second storage provider.
        builder.Services.AddSingleton(new ModuleDescriptor(
            ScriptedModule, ModuleCategory.ModelProvider, "Scripted chat client", "Deterministic model of the sample.")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Model", "Model", "Model name sent to the client.", false, false, "sample-scripted-model"),
                new ModuleParameterDefinition("ApiKey", "API key", "A secret parameter, to show masking.", false, true)
            ]
        });
        builder.Services.AddSingleton(new ModuleDescriptor(
            MemorySampleStorage.Name, ModuleCategory.Storage, "In-memory sample storage", "A second storage provider."));
        builder.Services.AddSingleton<IObjectStorage, MemorySampleStorage>();

        var app = builder.Build();
        app.UseLariWebApi();
        // A diagnostic for the sample: which storage provider the caller's tenant resolves for a usage.
        app.MapGet("/sample/storage/{usage}", async (
            string usage,
            System.Security.Claims.ClaimsPrincipal user,
            Lari.AI.Storage.Application.IStorageUsageResolver resolver,
            CancellationToken cancellationToken) =>
        {
            var tenant = user.FindFirst(Lari.AI.Core.Identity.Domain.LariClaimTypes.TenantId)?.Value ?? "default";
            var storage = await resolver.ResolveAsync(usage, tenant, cancellationToken);
            return Results.Ok(new { tenant, usage, provider = storage.ProviderName });
        });
        // Fails here, at start-up, when the key is missing or shorter than 32 characters.
        _ = app.Services.GetRequiredService<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>();
        return app;
    }

    /// <summary>Registers core tools and bootstraps module enablement. Call once after <see cref="Build"/>, before serving.</summary>
    public static Task InitializeAsync(WebApplication app, CancellationToken cancellationToken)
        => app.Services.InitializeLariCoreHostAsync(app.Configuration, cancellationToken: cancellationToken);
}

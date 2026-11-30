using Lari.AI.Channels.WhatsApp.Tests.Application.Fakes;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Webhooks;

/// <summary>
/// Boots a minimal host wired exactly like the production composition root:
/// <c>AddWhatsApp</c> + <c>MapWhatsAppWebhooks</c>, with module settings
/// supplied through host configuration and served over an in-process
/// TestServer. Used to exercise the webhook verify/receive surface over
/// real HTTP without any external network. Optional overrides let a test
/// tweak module settings and swap registrations (e.g. a throwing inbox).
/// </summary>
public sealed class WhatsAppWebhookTestHost : IAsyncLifetime
{
    private readonly IReadOnlyDictionary<string, string?> _overrides;
    private readonly Action<IServiceCollection>? _configureServices;
    private WebApplication? _app;

    public WhatsAppWebhookTestHost(
        IReadOnlyDictionary<string, string?>? overrides = null,
        Action<IServiceCollection>? configureServices = null)
    {
        _overrides = overrides ?? new Dictionary<string, string?>();
        _configureServices = configureServices;
    }

    public HttpClient Client { get; private set; } = null!;

    public IServiceProvider Services { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var configurationValues = new Dictionary<string, string?>
        {
            ["Modules:whatsapp:AppSecret"] = "test-app-secret",
            ["Modules:whatsapp:VerifyToken"] = "test-verify-token",
            ["Modules:whatsapp:AccessToken"] = "test-access-token",
            ["Modules:whatsapp:PhoneNumberId"] = "1234",
            ["Modules:whatsapp:WabaId"] = "waba-1",
            ["Modules:whatsapp:GraphApiVersion"] = "v23.0",
        };

        foreach (var (key, value) in _overrides)
        {
            configurationValues[key] = value;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configurationValues)
            .Build();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddConfiguration(configuration);
        builder.Services.AddLariStorageLocal(builder.Configuration);
        builder.Services.AddSingleton<IModuleRegistry, FakeModuleRegistry>();
        builder.Services.AddSingleton<IModuleEnablementStore, FakeModuleEnablementStore>();
        builder.Services.AddAuthorization(options =>
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build());
        builder.Services.AddWhatsApp(builder.Configuration);
        builder.Services.AddSingleton<IAgentRuntime>(
            _ => new FakeAgentRuntime((_, __) => FakeAgentRuntime.Output("test")));
        _configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseAuthorization();
        app.MapWhatsAppWebhooks();
        await app.StartAsync();

        _app = app;
        Client = app.GetTestClient();
        Services = app.Services;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private sealed class FakeModuleRegistry : IModuleRegistry
    {
        public IReadOnlyList<ModuleDescriptor> ListRegistered() => [];
    }

    private sealed class FakeModuleEnablementStore : IModuleEnablementStore
    {
        public ValueTask<ModuleEnablementRecord> GetAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ModuleEnablementRecord(tenantId, moduleName, true, DateTimeOffset.UtcNow, "test"));

        public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ModuleEnablementRecord>>([]);

        public ValueTask UpsertAsync(ModuleEnablementRecord record, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}

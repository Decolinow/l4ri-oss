using System.Diagnostics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.Common.Tests;

public sealed class SampleHostTests
{
    [Fact(Timeout = 120000)]
    public async Task The_host_validates_on_build_like_the_reference_host_and_resolves_the_services_examples_use()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var services = new ServiceCollection();
        services.AddLariSampleHost();
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        Assert.NotNull(provider.GetRequiredService<IAgentRuntime>());
        Assert.NotNull(provider.GetRequiredService<IToolRegistry>());
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Core.Retrieval.Ports.IRagCatalogStore>());
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Core.Retrieval.Ports.IVectorStore>());
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Core.Billing.Ports.IBudgetService>());
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Documents.DocumentParsingProvider>());
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Core.Memory.Ports.IMemoryContextInjector>());
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>());
    }

    [Fact(Timeout = 120000)]
    public async Task The_host_works_inside_a_web_application_builder_that_has_its_own_configuration()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        builder.Services.AddLariSampleHost();
        await using var app = builder.Build();

        Assert.NotNull(app.Services.GetRequiredService<IAgentRuntime>());
        Assert.NotNull(app.Services.GetRequiredService<Lari.AI.Core.Secrets.Ports.ISecretEncryptionService>());
    }

    [Fact(Timeout = 120000)]
    public async Task AddLariSampleHost_resolves_the_runtime_and_runs_a_trivial_agent_quickly()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // The first host in a process pays one-time JIT and type loading; the two-second budget is for a warm host.
        await RunGreeterAsync();
        var elapsed = await RunGreeterAsync();

        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Took {elapsed}.");
    }

    private static async Task<TimeSpan> RunGreeterAsync()
    {
        var chat = new ScriptedChatClient().Then(ScriptStep.Text("Hello from the script."));
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions { ChatClient = chat });
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });

        var stopwatch = Stopwatch.StartNew();
        await provider.EnableSampleModulesAsync();
        var runtime = provider.GetRequiredService<IAgentRuntime>();
        var agent = AgentDefinitions.CreateDefault(
            name: "greeter",
            description: "Says hello.",
            systemPrompt: "Be brief.",
            tools: [],
            chatClientName: SampleHostDefaults.ChatClientName,
            modelId: "scripted-model",
            tenantId: SampleHostDefaults.TenantId);
        var registry = provider.GetRequiredService<IMutableAgentRegistry>();
        await registry.RegisterAsync(agent, TestContext.Current.CancellationToken);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Hi") { TenantId = SampleHostDefaults.TenantId }, TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        stopwatch.Stop();
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced && e.Message == "Hello from the script.");
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        return stopwatch.Elapsed;
    }
}

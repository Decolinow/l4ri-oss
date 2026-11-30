using System.Net;
using System.Net.Http.Json;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Providers.LocalEcho;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class LocalEchoHostTests
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    [Fact]
    public async Task DefaultHost_RegistersNoLocalEchoProvider()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        Assert.DoesNotContain(
            factory.Services.GetServices<IChatClientFactory>(),
            chatFactory => chatFactory.ModuleName == LocalEchoServiceExtensions.ModuleName);
        Assert.DoesNotContain(
            factory.Services.GetRequiredService<IModuleRegistry>().ListRegistered(),
            module => module.Name == LocalEchoServiceExtensions.ModuleName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("OpenRouter")]
    public async Task EmptyOrOtherChatClientName_RegistersNoLocalEchoProvider(string chatClientName)
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["DefaultAgent:ChatClientName"] = chatClientName,
                ["DefaultAgent:ModelId"] = "some-model",
            },
        };
        using var client = factory.CreateClient();

        Assert.DoesNotContain(
            factory.Services.GetRequiredService<IModuleRegistry>().ListRegistered(),
            module => module.Name == LocalEchoServiceExtensions.ModuleName);
    }

    [Fact]
    public async Task SelectedProvider_AnswersADefaultAgentRunOnlyAfterTheTenantEnablesTheModule()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Authentication:TenantBootstrapAllowlist"] = "default",
                ["DefaultAgent:ChatClientName"] = "local-echo",
                ["DefaultAgent:ModelId"] = "local-echo-1",
            },
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var modules = await tenant.Client.GetFromJsonAsync<System.Text.Json.JsonElement>(
            "/api/admin/modules", JsonOptions, TestContext.Current.CancellationToken);
        var module = modules.EnumerateArray().Single(
            item => item.GetProperty("name").GetString() == "local-echo");
        Assert.False(module.GetProperty("isEnabled").GetBoolean());

        var blocked = await RunAsync(factory, tenant.Client, "hello before enabling");
        Assert.Equal(AgentRunEventType.RunFailed, blocked[^1].Type);

        var enable = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/local-echo",
            new { isEnabled = true },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

        var events = await RunAsync(factory, tenant.Client, "hello offline world");
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.Equal(
            "Local echo: hello offline world",
            string.Concat(events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Data?.ToString())));
    }

    private static async Task<IReadOnlyList<AgentRunEvent>> RunAsync(CoreApiFactory factory, HttpClient client, string input)
    {
        var created = await client.PostAsJsonAsync(
            "/api/lari/runs",
            new { useDefaultAgent = true, input },
            TestContext.Current.CancellationToken);
        created.EnsureSuccessStatusCode();
        var body = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(
            JsonOptions, TestContext.Current.CancellationToken);
        var runId = new AgentRunId(body.GetProperty("runId").GetGuid());

        var store = factory.Services.GetRequiredService<IAgentRunEventStore>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var events = await store.GetByRunAsync(runId, cancellationToken: timeout.Token);
            if (events.Count > 0 && events[^1].Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed)
            {
                return events;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }
}

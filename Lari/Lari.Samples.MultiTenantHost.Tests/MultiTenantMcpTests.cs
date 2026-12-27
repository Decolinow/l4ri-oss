using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lari.Samples.MultiTenantHost.Tests;

/// <summary>An MCP client with a personal access token calls an agent of the sample host.</summary>
public sealed class MultiTenantMcpTests
{
    private const string AgentName = "mcp-agent";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = 120000)]
    public async Task An_MCP_client_lists_and_calls_an_agent_of_the_sample_host()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting(MultiTenantSampleHost.EncryptionKeyName, "sample-test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkspaceDirectory", Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N")));
            builder.UseSetting("Lari:AgentProtocols:Mcp:Enabled", "true");
            builder.UseSetting("Lari:AgentProtocols:Agents:0", AgentName);
        });
        using var admin = factory.CreateClient();
        var password = "Pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)) + "-aA1!";
        const string tenantId = MultiTenantSampleHost.FirstTenant;
        await SendAsync(admin, HttpMethod.Post, "/api/auth/bootstrap",
            new { tenantId, userName = "admin", email = "admin@example.test", displayName = "admin", password });
        var login = await SendAsync(admin, HttpMethod.Post, "/api/auth/login", new { tenantId, identifier = "admin", password });
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
        await SendAsync(admin, HttpMethod.Put, "/api/admin/modules/sample-scripted", new { isEnabled = true });
        await SendAsync(admin, HttpMethod.Post, "/api/admin/agents", new
        {
            name = AgentName,
            description = "Sample agent.",
            systemPrompt = "You are a sample agent.",
            chatClientName = MultiTenantSampleHost.ScriptedClientName,
            modelId = "sample-scripted-model",
            temperature = 0.2,
            topP = 1.0,
            topK = 40,
            maxOutputTokens = 256,
            isEnabled = true,
            toolNames = Array.Empty<string>(),
            knowledgeBases = Array.Empty<string>(),
            tags = Array.Empty<string>()
        });
        var token = await SendAsync(admin, HttpMethod.Post, "/api/me/tokens",
            new { name = "mcp", permissions = new[] { LariPermissions.RunsExecute } });
        using var mcp = factory.CreateClient();
        mcp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.GetProperty("value").GetString());

        var listed = await McpAsync(mcp, "tools/list", new { });
        var called = await McpAsync(mcp, "tools/call", new { name = "agent_" + AgentName, arguments = new { message = "hello over MCP" } });

        Assert.Contains(listed.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("name").GetString() == "agent_" + AgentName);
        Assert.Equal("completed", called.GetProperty("structuredContent").GetProperty("status").GetString());
        Assert.Equal("Echo: hello over MCP", called.GetProperty("content")[0].GetProperty("text").GetString());
    }

    private static async Task<JsonElement> McpAsync(HttpClient client, string method, object parameters)
        => (await SendAsync(client, HttpMethod.Post, "/api/lari/mcp", new { jsonrpc = "2.0", id = 1, method, @params = parameters }))
            .GetProperty("result");

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
        using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
        return document.RootElement.Clone();
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiRunJourneyTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string Password = "Valid-password-42!";

    [Fact]
    public async Task RunHubNegotiation_RejectsAnonymousAndIssuesConnectionForAuthenticatedTenant()
    {
        await using var factory = new CoreApiFactory();
        using var anonymous = factory.CreateClient();
        using var content = new StringContent(string.Empty);

        var anonymousResponse = await anonymous.PostAsync(
            "/hubs/lari/runs/negotiate?negotiateVersion=1",
            content,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        using var authenticatedContent = new StringContent(string.Empty);
        var authenticatedResponse = await tenant.Client.PostAsync(
            "/hubs/lari/runs/negotiate?negotiateVersion=1",
            authenticatedContent,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, authenticatedResponse.StatusCode);
        using var payload = JsonDocument.Parse(
            await authenticatedResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.False(string.IsNullOrWhiteSpace(payload.RootElement.GetProperty("connectionId").GetString()));
    }

    [Fact]
    public async Task RunHubWebSocket_AuthenticatesAndReplaysDurableRunHistory()
    {
        using var factory = new CoreRunApiFactory(new DeterministicCoreChatClient());
        using var owner = await CreateAuthenticatedClientAsync(factory, "hub-owner");

        var createResponse = await owner.PostAsJsonAsync(
            "/api/lari/runs",
            new { useDefaultAgent = true, input = "replay this run over SignalR" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateRunResponse>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        var runId = created!.RunId;

        var storedEvents = await PollUntilEventsAsync(
            factory,
            runId,
            AgentRunEventType.RunCompleted);
        Assert.Contains(storedEvents, runEvent => runEvent.Type == AgentRunEventType.RunStarted);

        using var socket = await ConnectAuthenticatedRunHubAsync(factory, owner);

        var subscribe = JsonSerializer.Serialize(new
        {
            type = 1,
            invocationId = "subscribe-1",
            target = "SubscribeRun",
            arguments = new object?[] { runId, null },
        }, JsonOptions) + "\u001e";
        await SendWebSocketTextAsync(socket, subscribe, TestContext.Current.CancellationToken);

        var replayedEvents = new List<(long Sequence, string Type)>();
        var subscriptionCompleted = false;
        using var replayTimeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        replayTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!subscriptionCompleted)
        {
            var frame = await ReceiveWebSocketTextAsync(socket, replayTimeout.Token);
            foreach (var record in frame.Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                using var message = JsonDocument.Parse(record);
                var root = message.RootElement;
                if (!root.TryGetProperty("type", out var messageType))
                {
                    continue;
                }

                if (messageType.GetInt32() == 3
                    && root.TryGetProperty("invocationId", out var completedInvocationId)
                    && string.Equals(completedInvocationId.GetString(), "subscribe-1", StringComparison.Ordinal))
                {
                    Assert.False(root.TryGetProperty("error", out _));
                    subscriptionCompleted = true;
                    continue;
                }

                if (messageType.GetInt32() != 1
                    || !root.TryGetProperty("target", out var target)
                    || !string.Equals(target.GetString(), "OnEvent", StringComparison.Ordinal))
                {
                    continue;
                }

                var eventType = root.GetProperty("arguments")[0].GetProperty("type");
                var eventTypeName = eventType.ValueKind == JsonValueKind.String
                    ? eventType.GetString()!
                    : ((AgentRunEventType)eventType.GetInt32()).ToString();
                var sequence = root.GetProperty("arguments")[0].GetProperty("sequence").GetInt64();
                replayedEvents.Add((sequence, eventTypeName));
            }
        }

        Assert.Equal(
            storedEvents.Select(runEvent => (runEvent.Sequence, runEvent.Type.ToString())),
            replayedEvents);
    }

    [Fact]
    public async Task RunHubWebSocket_DeniesForeignTenantBeforeSendingDurableHistory()
    {
        using var factory = new CoreRunApiFactory(new DeterministicCoreChatClient());
        using var owner = await CreateAuthenticatedClientAsync(factory, "hub-private-owner");
        using var foreignTenant = await CreateOtherTenantClientAsync(factory, owner, "hub-private-owner");

        var createResponse = await owner.PostAsJsonAsync(
            "/api/lari/runs",
            new { useDefaultAgent = true, input = "this history belongs to the first tenant" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateRunResponse>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        var runId = created!.RunId;
        var storedEvents = await PollUntilEventsAsync(
            factory,
            runId,
            AgentRunEventType.RunCompleted);
        Assert.NotEmpty(storedEvents);

        using var socket = await ConnectAuthenticatedRunHubAsync(factory, foreignTenant);
        var subscribe = JsonSerializer.Serialize(new
        {
            type = 1,
            invocationId = "foreign-subscribe-1",
            target = "SubscribeRun",
            arguments = new object?[] { runId, null },
        }, JsonOptions) + "\u001e";
        await SendWebSocketTextAsync(socket, subscribe, TestContext.Current.CancellationToken);

        var deliveredEventCount = 0;
        var accessDenied = false;
        using var denialTimeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        denialTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!accessDenied)
        {
            var frame = await ReceiveWebSocketTextAsync(socket, denialTimeout.Token);
            foreach (var record in frame.Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
            {
                using var message = JsonDocument.Parse(record);
                var root = message.RootElement;
                if (!root.TryGetProperty("type", out var messageType))
                {
                    continue;
                }

                if (messageType.GetInt32() == 1
                    && root.TryGetProperty("target", out var target)
                    && string.Equals(target.GetString(), "OnEvent", StringComparison.Ordinal))
                {
                    deliveredEventCount += 1;
                    continue;
                }

                if (messageType.GetInt32() == 3
                    && root.TryGetProperty("invocationId", out var invocationId)
                    && string.Equals(invocationId.GetString(), "foreign-subscribe-1", StringComparison.Ordinal))
                {
                    Assert.True(root.TryGetProperty("error", out var error));
                    Assert.Contains("Run not found or access denied.", error.GetString()!, StringComparison.Ordinal);
                    accessDenied = true;
                }
            }
        }

        Assert.Equal(0, deliveredEventCount);
    }

    [Fact]
    public async Task RunEndpoint_CompletesThroughCoreRuntime_AndIsTenantScoped()
    {
        using var factory = new CoreRunApiFactory(new DeterministicCoreChatClient());
        using var owner = await CreateAuthenticatedClientAsync(factory, "core-owner");
        using var otherTenant = await CreateOtherTenantClientAsync(factory, owner, "core-owner");

        var createResponse = await owner.PostAsJsonAsync(
            "/api/lari/runs",
            new { useDefaultAgent = true, input = "complete this OSS host journey" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateRunResponse>(
            JsonOptions,
            TestContext.Current.CancellationToken);

        var completed = await PollUntilTerminalAsync(factory, created!.RunId);
        Assert.Equal(AgentRunState.Completed, completed.State);
        Assert.Equal("default", completed.TenantId);

        var events = await PollUntilEventsAsync(
            factory,
            created.RunId,
            AgentRunEventType.RunCompleted);
        Assert.Contains(events, runEvent => runEvent.Type == AgentRunEventType.RunStarted);
        Assert.Contains(events, runEvent => runEvent.Type == AgentRunEventType.OutputDeltaProduced
            && runEvent.Message == "Echo: complete this OSS host journey");
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.All(events, runEvent => Assert.Equal("default", runEvent.TenantId));
        // The run trace shows the final response from the completion event.
        var completedData = JsonSerializer.SerializeToElement(events[^1].Data, JsonOptions);
        Assert.Equal("Echo: complete this OSS host journey", completedData.GetProperty("output").GetString());
        Assert.False(completedData.GetProperty("outputTruncated").GetBoolean());

        var visibleEvents = await owner.GetAsync(
            $"/api/lari/runs/{created.RunId}/events",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, visibleEvents.StatusCode);
        Assert.Contains("outputTruncated", await visibleEvents.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var foreignEvents = await otherTenant.GetAsync(
            $"/api/lari/runs/{created.RunId}/events",
            TestContext.Current.CancellationToken);
        var foreignCancel = await otherTenant.PostAsync(
            $"/api/lari/runs/{created.RunId}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignEvents.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignCancel.StatusCode);
    }

    [Fact]
    public async Task RunHistoryEndpoint_IsOwnerScopedAndReturnsRecentRunSummaries()
    {
        using var factory = new CoreRunApiFactory(new DeterministicCoreChatClient());
        using var owner = await CreateAuthenticatedClientAsync(factory, "run-history-owner");
        using var member = await CreateRoleClientAsync(factory, owner, "run-history-member", LariRoles.Viewer);

        var createResponse = await owner.PostAsJsonAsync(
            "/api/lari/runs",
            new { useDefaultAgent = true, input = "Review the release checklist" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateRunResponse>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        var completed = await PollUntilTerminalAsync(factory, created!.RunId);
        Assert.Equal(AgentRunState.Completed, completed.State);

        using var ownerHistory = await owner.GetAsync("/api/lari/runs?limit=10", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ownerHistory.StatusCode);
        using var ownerPayload = JsonDocument.Parse(await ownerHistory.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var ownerItems = ownerPayload.RootElement.GetProperty("items");
        Assert.Contains(ownerItems.EnumerateArray(), item =>
            item.GetProperty("runId").GetGuid() == created.RunId
            && item.GetProperty("summary").GetString() == "Review the release checklist"
            && item.GetProperty("state").GetString() == "Completed");

        using var memberHistory = await member.GetAsync("/api/lari/runs", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, memberHistory.StatusCode);
        using var memberPayload = JsonDocument.Parse(await memberHistory.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(memberPayload.RootElement.GetProperty("items").EnumerateArray());

        using var invalidLimit = await owner.GetAsync("/api/lari/runs?limit=101", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidLimit.StatusCode);
    }

    [Fact]
    public async Task RunResponses_NeverExposeThePausedTranscriptOfARun()
    {
        using var factory = new CoreRunApiFactory(new DeterministicCoreChatClient());
        using var owner = await CreateAuthenticatedClientAsync(factory, "run-transcript-owner");
        var ownerProfile = await owner.GetFromJsonAsync<JsonElement>(
            "/api/auth/me",
            JsonOptions,
            TestContext.Current.CancellationToken);
        var ownerId = ownerProfile.GetProperty("userId").GetString();

        var runId = Guid.NewGuid();
        await factory.Services.GetRequiredService<IRunStore>().CreateAsync(
            new AgentRun(
                new AgentRunId(runId),
                new AgentId(Guid.NewGuid()),
                new AgentVersionId(Guid.NewGuid()),
                AgentRunState.WaitingForApproval,
                "run with a stored transcript",
                "default",
                DateTimeOffset.UtcNow)
            {
                UserId = ownerId!,
                ToolCallCheckpoint = new ToolCallCheckpoint(
                    [new ToolCallCheckpointEntry("call-1", "Tool", "{}")],
                    [],
                    WaitingForApprovalCallId: "call-1",
                    TranscriptJson: "[{\"secret-transcript-marker\":true}]")
            },
            TestContext.Current.CancellationToken);

        foreach (var path in new[] { "/api/lari/runs?limit=10", $"/api/lari/runs/{runId}/events" })
        {
            using var response = await owner.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("secret-transcript-marker", body, StringComparison.Ordinal);
            Assert.DoesNotContain("transcriptJson", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RunEndpoint_CooperativelyCancelsAndPersistsTerminalEvent()
    {
        var blockingClient = new BlockingCoreChatClient();
        using var factory = new CoreRunApiFactory(blockingClient);
        using var owner = await CreateAuthenticatedClientAsync(factory, "cancel-owner");
        using var otherTenant = await CreateOtherTenantClientAsync(factory, owner, "cancel-owner");

        var createResponse = await owner.PostAsJsonAsync(
            "/api/lari/runs",
            new { useDefaultAgent = true, input = "wait until cancellation" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateRunResponse>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        Assert.NotNull(created);

        await blockingClient.WaitUntilStartedAsync(TestContext.Current.CancellationToken);

        var foreignCancel = await otherTenant.PostAsync(
            $"/api/lari/runs/{created!.RunId}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignCancel.StatusCode);

        var cancelResponse = await owner.PostAsync(
            $"/api/lari/runs/{created.RunId}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, cancelResponse.StatusCode);

        var terminalRun = await PollUntilTerminalAsync(factory, created.RunId);
        Assert.Equal(AgentRunState.Cancelled, terminalRun.State);

        var events = await PollUntilEventsAsync(
            factory,
            created.RunId,
            AgentRunEventType.RunCancelled);
        Assert.Equal(AgentRunEventType.RunCancelled, events[^1].Type);

        var visibleEvents = await owner.GetAsync(
            $"/api/lari/runs/{created.RunId}/events",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, visibleEvents.StatusCode);

        var foreignEvents = await otherTenant.GetAsync(
            $"/api/lari/runs/{created.RunId}/events",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignEvents.StatusCode);
    }

    [Fact]
    public async Task RunEventsAndCancellation_AreLimitedToOwnerOrTenantAdministrator()
    {
        using var factory = new CoreRunApiFactory(new DeterministicCoreChatClient());
        using var owner = await CreateAuthenticatedClientAsync(factory, "run-access-owner");
        var ownerProfile = await owner.GetFromJsonAsync<JsonElement>(
            "/api/auth/me",
            JsonOptions,
            TestContext.Current.CancellationToken);
        var ownerId = ownerProfile.GetProperty("userId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(ownerId));

        using var sameTenantMember = await CreateRoleClientAsync(
            factory,
            owner,
            "run-access-member",
            LariRoles.Viewer);
        using var sameTenantAdministrator = await CreateRoleClientAsync(
            factory,
            owner,
            "run-access-admin",
            LariRoles.Administrator);

        var runId = Guid.NewGuid();
        await factory.Services.GetRequiredService<IRunStore>().CreateAsync(
            new AgentRun(
                new AgentRunId(runId),
                new AgentId(Guid.NewGuid()),
                new AgentVersionId(Guid.NewGuid()),
                AgentRunState.Running,
                "seeded owner-scoped run",
                "default",
                DateTimeOffset.UtcNow)
            {
                UserId = ownerId!
            },
            TestContext.Current.CancellationToken);

        using var ownerEvents = await owner.GetAsync(
            $"/api/lari/runs/{runId}/events",
            TestContext.Current.CancellationToken);
        using var memberEvents = await sameTenantMember.GetAsync(
            $"/api/lari/runs/{runId}/events",
            TestContext.Current.CancellationToken);
        using var administratorEvents = await sameTenantAdministrator.GetAsync(
            $"/api/lari/runs/{runId}/events",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ownerEvents.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, memberEvents.StatusCode);
        Assert.Equal(HttpStatusCode.OK, administratorEvents.StatusCode);

        using var memberCancellation = await sameTenantMember.PostAsync(
            $"/api/lari/runs/{runId}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        using var ownerCancellation = await owner.PostAsync(
            $"/api/lari/runs/{runId}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        using var administratorCancellation = await sameTenantAdministrator.PostAsync(
            $"/api/lari/runs/{runId}/cancel",
            content: null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, memberCancellation.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, ownerCancellation.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, administratorCancellation.StatusCode);
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(
        CoreRunApiFactory factory,
        string userName)
    {
        var client = factory.CreateClient();
        var bootstrap = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId = "default",
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);

        var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId = "default", identifier = userName, password = Password },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginResult = await login.Content.ReadFromJsonAsync<LoginResult>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", loginResult!.AccessToken);
        return client;
    }

    private static async Task<HttpClient> CreateRoleClientAsync(
        CoreRunApiFactory factory,
        HttpClient administrator,
        string namePrefix,
        string role)
    {
        var userName = $"{namePrefix}-{Guid.NewGuid():N}"[..32];
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password,
                profileIds = new[] { role.ToLowerInvariant() }
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var client = factory.CreateClient();
        try
        {
            using var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId = "default", identifier = userName, password = Password },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var loginResult = await login.Content.ReadFromJsonAsync<LoginResult>(
                JsonOptions,
                TestContext.Current.CancellationToken);
            Assert.False(string.IsNullOrWhiteSpace(loginResult?.AccessToken));
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", loginResult!.AccessToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<HttpClient> CreateOtherTenantClientAsync(
        CoreRunApiFactory factory,
        HttpClient owner,
        string userName)
    {
        var createTenant = await owner.PostAsJsonAsync(
            "/api/admin/tenants",
            new { tenantId = "tenant-b", displayName = "Tenant B" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createTenant.StatusCode);

        var enableMultiTenant = await owner.PutAsJsonAsync(
            "/api/admin/tenants/mode",
            new { tenantMode = "MultiTenant" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableMultiTenant.StatusCode);

        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId = "tenant-b", identifier = userName, password = Password },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginResult = await login.Content.ReadFromJsonAsync<LoginResult>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", loginResult!.AccessToken);
        return client;
    }

    private static async Task<AgentRun> PollUntilTerminalAsync(CoreRunApiFactory factory, Guid runId)
    {
        var runStore = factory.Services.GetRequiredService<IRunStore>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        while (true)
        {
            var run = await runStore.GetAsync(new AgentRunId(runId), "default", timeout.Token);
            if (run is not null
                && run.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut)
            {
                return run;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private static async Task<IReadOnlyList<AgentRunEvent>> PollUntilEventsAsync(
        CoreRunApiFactory factory,
        Guid runId,
        AgentRunEventType terminalEvent)
    {
        var eventStore = factory.Services.GetRequiredService<IAgentRunEventStore>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        while (true)
        {
            var events = await eventStore.GetByRunAsync(
                new AgentRunId(runId),
                cancellationToken: timeout.Token);
            if (events.Count > 0 && events[^1].Type == terminalEvent)
            {
                return events;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private static async Task SendWebSocketTextAsync(
        WebSocket socket,
        string text,
        CancellationToken cancellationToken)
        => await socket.SendAsync(
            new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)),
            WebSocketMessageType.Text,
            endOfMessage: true,
            cancellationToken: cancellationToken);

    private static async Task<WebSocket> ConnectAuthenticatedRunHubAsync(
        CoreRunApiFactory factory,
        HttpClient authenticatedClient)
    {
        using var negotiateResponse = await authenticatedClient.PostAsync(
            "/hubs/lari/runs/negotiate?negotiateVersion=1",
            new StringContent(string.Empty),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, negotiateResponse.StatusCode);
        var negotiation = await negotiateResponse.Content.ReadFromJsonAsync<HubNegotiationResponse>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(negotiation?.ConnectionToken));

        var authorization = authenticatedClient.DefaultRequestHeaders.Authorization?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(authorization));
        var webSocketClient = factory.Server.CreateWebSocketClient();
        webSocketClient.ConfigureRequest = request =>
        {
            request.Headers["Authorization"] = authorization;
        };
        var webSocketUri = new UriBuilder(factory.Server.BaseAddress)
        {
            Scheme = "ws",
            Path = "/hubs/lari/runs",
            Query = $"id={Uri.EscapeDataString(negotiation!.ConnectionToken)}",
        }.Uri;

        var socket = await webSocketClient.ConnectAsync(
            webSocketUri,
            cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            await SendWebSocketTextAsync(
                socket,
                "{\"protocol\":\"json\",\"version\":1}\u001e",
                TestContext.Current.CancellationToken);
            var handshake = await ReceiveWebSocketTextAsync(socket, TestContext.Current.CancellationToken);
            Assert.Contains("{}\u001e", handshake, StringComparison.Ordinal);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<string> ReceiveWebSocketTextAsync(
        WebSocket socket,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(message.ToArray());
    }

    private sealed record CreateRunResponse(Guid RunId, Guid SessionId);
    private sealed record LoginResult(string AccessToken);
    private sealed record HubNegotiationResponse(string ConnectionToken);

    private sealed class CoreRunApiFactory(IChatClient chatClient) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-core-run-api-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "test-core-chat");
            builder.UseSetting("DefaultAgent:ModelId", "test-core-model");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new CoreChatClientProvider(chatClient));
            });
        }
    }

    private sealed class CoreChatClientProvider(IChatClient chatClient) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => chatClient;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["test-core-chat"];

        public ValueTask<IChatClient?> GetClientAsync(
            string? name,
            string? tenantId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IChatClient?>(chatClient);
        }
    }

    private class DeterministicCoreChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? string.Empty;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"Echo: {input}")));
        }

        public virtual async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            var input = messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? string.Empty;
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"Echo: {input}");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class BlockingCoreChatClient : DeterministicCoreChatClient
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilStartedAsync(CancellationToken cancellationToken)
            => _started.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Ending the stream normally lets the runtime emit its canonical RunCancelled event.
            }

            yield break;
        }
    }
}

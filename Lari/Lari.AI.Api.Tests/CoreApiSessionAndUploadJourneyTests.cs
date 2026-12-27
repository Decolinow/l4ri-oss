using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiSessionAndUploadJourneyTests
{
    [Fact]
    public async Task CreateSession_RefusesAnUnknownAgentAndAcceptsAnExistingOne()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var unknown = await tenant.Client.PostAsJsonAsync(
            "/api/lari/sessions",
            new { title = "Ghost agent", agentId = Guid.NewGuid() },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var listed = JsonDocument.Parse(
            await tenant.Client.GetStringAsync("/api/lari/sessions", cancellationToken));
        Assert.DoesNotContain(
            listed.RootElement.EnumerateArray(),
            session => session.GetProperty("title").GetString() == "Ghost agent");

        using var enableProvider = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableProvider.StatusCode);
        using var createAgent = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            new
            {
                name = $"session-agent-{Guid.NewGuid():N}",
                description = "Agent for the session test",
                systemPrompt = "You are a deterministic test agent.",
                chatClientName = "openrouter",
                modelId = "openai/gpt-4o-mini",
                temperature = 0.5,
                topP = 1.0,
                topK = 40,
                maxOutputTokens = 512,
                isEnabled = true,
                toolNames = Array.Empty<string>(),
                knowledgeBases = Array.Empty<string>(),
                tags = Array.Empty<string>()
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createAgent.StatusCode);
        using var agent = JsonDocument.Parse(await createAgent.Content.ReadAsStringAsync(cancellationToken));
        var agentId = agent.RootElement.GetProperty("id").GetGuid();

        using var known = await tenant.Client.PostAsJsonAsync(
            "/api/lari/sessions",
            new { title = "Real agent", agentId },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, known.StatusCode);
        using var knownBody = JsonDocument.Parse(await known.Content.ReadAsStringAsync(cancellationToken));
        Assert.EndsWith(
            $"/api/lari/sessions/{knownBody.RootElement.GetProperty("id").GetGuid()}/history",
            known.Headers.Location?.ToString());

        using var noAgent = await tenant.Client.PostAsJsonAsync(
            "/api/lari/sessions",
            new { title = "No agent" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, noAgent.StatusCode);
    }

    [Fact]
    public async Task Sessions_BindToAuthenticatedOwner_AndHideAnotherUsersSessionWithinTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var createResponse = await owner.Client.PostAsJsonAsync(
            "/api/lari/sessions",
            new { title = "Owner session", tenantId = "forged-tenant" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        using var createdDocument = JsonDocument.Parse(
            await createResponse.Content.ReadAsStringAsync(cancellationToken));
        var created = createdDocument.RootElement;
        var ownSessionId = created.GetProperty("id").GetGuid();
        Assert.Equal(owner.TenantId, created.GetProperty("tenantId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(created.GetProperty("userId").GetString()));

        var foreignOwnerId = $"another-user-{Guid.NewGuid():N}";
        var foreignSession = new ChatSession(
            Guid.NewGuid(),
            owner.TenantId,
            DateTimeOffset.UtcNow,
            foreignOwnerId)
        {
            Title = "Another user's private session"
        };
        await factory.Services.GetRequiredService<IChatSessionStore>()
            .UpsertAsync(foreignSession, cancellationToken);

        using var listResponse = await owner.Client.GetAsync("/api/lari/sessions", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listDocument = JsonDocument.Parse(
            await listResponse.Content.ReadAsStringAsync(cancellationToken));
        var listedSessionIds = listDocument.RootElement.EnumerateArray()
            .Select(session => session.GetProperty("id").GetGuid())
            .ToArray();
        Assert.Contains(ownSessionId, listedSessionIds);
        Assert.DoesNotContain(foreignSession.Id, listedSessionIds);

        using var ownHistory = await owner.Client.GetAsync(
            $"/api/lari/sessions/{ownSessionId}/history",
            cancellationToken);
        using var ownEvents = await owner.Client.GetAsync(
            $"/api/lari/sessions/{ownSessionId}/history/events",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, ownHistory.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ownEvents.StatusCode);

        using var foreignHistory = await owner.Client.GetAsync(
            $"/api/lari/sessions/{foreignSession.Id}/history",
            cancellationToken);
        using var foreignEvents = await owner.Client.GetAsync(
            $"/api/lari/sessions/{foreignSession.Id}/history/events",
            cancellationToken);
        using var foreignDelete = await owner.Client.DeleteAsync(
            $"/api/lari/sessions/{foreignSession.Id}",
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignHistory.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignEvents.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignDelete.StatusCode);
    }

    [Fact]
    public async Task DeleteSession_RemovesItsRunsAndRunEvents()
    {
        await using var factory = new CoreApiFactory();
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var createResponse = await owner.Client.PostAsJsonAsync("/api/lari/sessions", new { title = "To delete" }, cancellationToken);
        using var createdDocument = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync(cancellationToken));
        var sessionId = createdDocument.RootElement.GetProperty("id").GetGuid();

        var runs = factory.Services.GetRequiredService<Lari.AI.Core.Runs.Ports.IRunStore>();
        var events = factory.Services.GetRequiredService<Lari.AI.Core.Runs.Ports.IAgentRunEventStore>();
        var run = new Lari.AI.Core.Runs.Domain.AgentRun(
            Lari.AI.Core.Runs.Domain.AgentRunId.Create(),
            new Lari.AI.Core.Agents.Domain.AgentId(Guid.NewGuid()),
            new Lari.AI.Core.Agents.Domain.AgentVersionId(Guid.NewGuid()),
            Lari.AI.Core.Runs.Domain.AgentRunState.Created,
            "secret question",
            owner.TenantId,
            DateTimeOffset.UtcNow) { SessionId = sessionId.ToString() };
        await runs.CreateAsync(run, cancellationToken);
        await events.AppendAsync(
            new Lari.AI.Core.Runs.Domain.AgentRunEvent(
                Lari.AI.Core.Runs.Domain.AgentRunEventType.OutputDeltaProduced, "secret answer", DateTimeOffset.UtcNow)
            {
                RunId = run.Id,
                SessionId = sessionId.ToString(),
                TenantId = owner.TenantId,
                Sequence = 1
            },
            cancellationToken);

        using var deleted = await owner.Client.DeleteAsync($"/api/lari/sessions/{sessionId}", cancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Null(await runs.GetAsync(run.Id, owner.TenantId, cancellationToken));
        Assert.Empty(await events.GetBySessionAsync(sessionId.ToString(), cancellationToken: cancellationToken));
        Assert.Empty(await events.GetByRunAsync(run.Id, cancellationToken: cancellationToken));
    }

    [Fact]
    public async Task RenameSession_ChangesTheTitle_ValidatesIt_AndHidesAnotherUsersSession()
    {
        await using var factory = new CoreApiFactory();
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var createResponse = await owner.Client.PostAsJsonAsync(
            "/api/lari/sessions", new { title = "Before" }, cancellationToken);
        using var createdDocument = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync(cancellationToken));
        var id = createdDocument.RootElement.GetProperty("id").GetGuid();

        using var renamed = await owner.Client.PatchAsJsonAsync(
            $"/api/lari/sessions/{id}", new { title = "  After  " }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        using var renamedDocument = JsonDocument.Parse(await renamed.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("After", renamedDocument.RootElement.GetProperty("title").GetString());
        using var listed = JsonDocument.Parse(await owner.Client.GetStringAsync("/api/lari/sessions", cancellationToken));
        Assert.Contains(
            listed.RootElement.EnumerateArray(),
            session => session.GetProperty("id").GetGuid() == id && session.GetProperty("title").GetString() == "After");

        foreach (var invalid in new[] { "", "   ", new string('x', SessionsController.MaxTitleLength + 1) })
        {
            using var refused = await owner.Client.PatchAsJsonAsync(
                $"/api/lari/sessions/{id}", new { title = invalid }, cancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using var missingTitle = await owner.Client.PatchAsJsonAsync(
            $"/api/lari/sessions/{id}", new { }, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingTitle.StatusCode);

        using var atLimit = await owner.Client.PatchAsJsonAsync(
            $"/api/lari/sessions/{id}", new { title = new string('x', SessionsController.MaxTitleLength) }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);

        var foreignSession = new ChatSession(Guid.NewGuid(), owner.TenantId, DateTimeOffset.UtcNow, $"another-user-{Guid.NewGuid():N}")
        {
            Title = "Another user's private session"
        };
        var store = factory.Services.GetRequiredService<IChatSessionStore>();
        await store.UpsertAsync(foreignSession, cancellationToken);
        using var foreignRename = await owner.Client.PatchAsJsonAsync(
            $"/api/lari/sessions/{foreignSession.Id}", new { title = "Hijacked" }, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignRename.StatusCode);
        Assert.Equal("Another user's private session", (await store.GetAsync(foreignSession.Id, owner.TenantId, cancellationToken))!.Title);

        using var unknown = await owner.Client.PatchAsJsonAsync(
            $"/api/lari/sessions/{Guid.NewGuid()}", new { title = "Ghost" }, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task FileUpload_ParsesSmallText_AndDeclaresThe25MiBRequestLimit()
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            "l4ri-core-upload-journey",
            Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new CoreApiFactory
            {
                Settings = new Dictionary<string, string?>
                {
                    ["Agent:WorkingDirectory"] = workingDirectory
                }
            };
            await using var owner = await CoreApiTestTenant.CreateAsync(factory);

            var action = typeof(FileUploadController).GetMethod(
                nameof(FileUploadController.UploadAndParse),
                BindingFlags.Instance | BindingFlags.Public);
            Assert.NotNull(action);
            var sizeLimit = action!.GetCustomAttribute<RequestSizeLimitAttribute>();
            Assert.NotNull(sizeLimit);
            var requestSizeLimit = Assert.IsAssignableFrom<IRequestSizeLimitMetadata>(sizeLimit);
            Assert.Equal<long?>(25L * 1024 * 1024, requestSizeLimit.MaxRequestBodySize);

            using var multipart = new MultipartFormDataContent();
            using var upload = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("line one\nline two"));
            upload.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            multipart.Add(upload, "file", "journey.txt");

            using var response = await owner.Client.PostAsync(
                "/api/FileUpload/parse",
                multipart,
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var body = document.RootElement;
            Assert.Equal("journey.txt", body.GetProperty("fileName").GetString());
            Assert.Equal("line one\nline two", body.GetProperty("content").GetString());
            Assert.False(body.GetProperty("contentOmitted").GetBoolean());
            Assert.Equal(2, body.GetProperty("lineCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, body.GetProperty("warning").ValueKind);

            using var blank = new MultipartFormDataContent();
            using var blankFile = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("  \n  "));
            blankFile.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            blank.Add(blankFile, "file", "blank.txt");
            using var blankResponse = await owner.Client.PostAsync("/api/FileUpload/parse", blank, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, blankResponse.StatusCode);
            using var blankDocument = JsonDocument.Parse(
                await blankResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Contains("No text could be extracted", blankDocument.RootElement.GetProperty("warning").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
        }
    }
}

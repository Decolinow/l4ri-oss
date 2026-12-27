using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed partial class CoreApiLargeChatInputJourneyTests
{
    /// <summary>A long conversation is read page by page: each page says whether older messages exist and where to continue.</summary>
    [Fact]
    public async Task TheHistory_IsReadPageByPageWithABeforeCursor_AndSaysWhenMoreExists()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var created = await tenant.Client.PostAsJsonAsync("/api/lari/sessions", new { }, ct);
        created.EnsureSuccessStatusCode();
        var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        var store = factory.Services.GetRequiredService<IChatMessageStore>();
        for (var index = 1; index <= 7; index++)
        {
            await store.AddAsync(
                new ChatMessageRecord(Guid.NewGuid(), sessionId, index % 2 == 1 ? ChatRole.User : ChatRole.Assistant, DateTimeOffset.UtcNow.AddSeconds(index))
                {
                    TenantId = tenant.TenantId,
                    Content = $"message {index}"
                },
                ct);
        }

        var newest = await tenant.Client.GetAsync($"/api/lari/sessions/{sessionId}/history?limit=3", ct);
        var newestItems = (await newest.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().ToArray();
        Assert.Equal(["message 5", "message 6", "message 7"], newestItems.Select(item => item.GetProperty("content").GetString()));
        Assert.Equal("true", newest.Headers.GetValues("X-Lari-Has-More").Single());

        var cursor = newest.Headers.GetValues("X-Lari-Next-Before").Single();
        var older = await tenant.Client.GetAsync($"/api/lari/sessions/{sessionId}/history?limit=3&before={cursor}", ct);
        var olderItems = (await older.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().ToArray();
        Assert.Equal(["message 2", "message 3", "message 4"], olderItems.Select(item => item.GetProperty("content").GetString()));
        Assert.Equal("true", older.Headers.GetValues("X-Lari-Has-More").Single());

        var oldest = await tenant.Client.GetAsync($"/api/lari/sessions/{sessionId}/history?limit=3&before={older.Headers.GetValues("X-Lari-Next-Before").Single()}", ct);
        var oldestItems = (await oldest.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().ToArray();
        Assert.Equal(["message 1"], oldestItems.Select(item => item.GetProperty("content").GetString()));
        Assert.Equal("false", oldest.Headers.GetValues("X-Lari-Has-More").Single());
    }

    /// <summary>The list of conversations says when it goes on and takes an offset.</summary>
    [Fact]
    public async Task TheSessionList_TakesALimitAndAnOffset_AndSaysWhenMoreExists()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        for (var index = 0; index < 3; index++)
        {
            (await tenant.Client.PostAsJsonAsync("/api/lari/sessions", new { }, ct)).EnsureSuccessStatusCode();
        }

        var first = await tenant.Client.GetAsync("/api/lari/sessions?limit=2", ct);
        Assert.Equal(2, (await first.Content.ReadFromJsonAsync<JsonElement>(ct)).GetArrayLength());
        Assert.Equal("true", first.Headers.GetValues("X-Lari-Has-More").Single());
        var second = await tenant.Client.GetAsync($"/api/lari/sessions?limit=2&offset={first.Headers.GetValues("X-Lari-Next-Offset").Single()}", ct);
        Assert.Equal(1, (await second.Content.ReadFromJsonAsync<JsonElement>(ct)).GetArrayLength());
        Assert.Equal("false", second.Headers.GetValues("X-Lari-Has-More").Single());
    }

    /// <summary>The list pages by an opaque cursor, refuses a cursor it did not issue or one next to an offset, and caps the old offset.</summary>
    [Fact]
    public async Task TheSessionList_PagesByCursor_AndRefusesABadCursorOrADeepOffset()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        for (var index = 0; index < 5; index++)
        {
            (await tenant.Client.PostAsJsonAsync("/api/lari/sessions", new { }, ct)).EnsureSuccessStatusCode();
        }

        var ids = new List<string>();
        string? cursor = null;
        string? lastCursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var url = cursor is null ? "/api/lari/sessions?limit=2" : $"/api/lari/sessions?limit=2&cursor={Uri.EscapeDataString(cursor)}";
            var response = await tenant.Client.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            ids.AddRange((await response.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().Select(item => item.GetProperty("id").GetString()!));
            if (!response.Headers.TryGetValues("X-Lari-Next-Cursor", out var next))
            {
                Assert.Equal("false", response.Headers.GetValues("X-Lari-Has-More").Single());
                break;
            }

            cursor = next.Single();
            lastCursor = cursor;
        }

        Assert.Equal(5, ids.Distinct().Count());
        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.Client.GetAsync("/api/lari/sessions?cursor=nope", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.Client.GetAsync($"/api/lari/sessions?cursor={Uri.EscapeDataString(lastCursor!)}&offset=1", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.Client.GetAsync("/api/lari/sessions?offset=1000000", ct)).StatusCode);
    }

    /// <summary>The owner of a conversation rates an answer by its run, and the history says how it was rated.</summary>
    [Fact]
    public async Task AnAnswerIsRatedByItsRun_AndTheHistoryCarriesTheRating()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var created = await (await tenant.Client.PostAsJsonAsync("/api/lari/sessions", new { }, ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
        var sessionId = created.GetProperty("id").GetGuid();
        var runId = Guid.NewGuid();
        await factory.Services.GetRequiredService<IRunStore>().CreateAsync(
            new AgentRun(new AgentRunId(runId), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "question", tenant.TenantId, DateTimeOffset.UtcNow)
            {
                SessionId = sessionId.ToString()
            },
            ct);
        await factory.Services.GetRequiredService<IChatMessageStore>().AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Assistant, DateTimeOffset.UtcNow)
            {
                TenantId = tenant.TenantId,
                Content = "answer",
                RunId = runId
            },
            ct);
        var path = $"/api/lari/sessions/{sessionId}/runs/{runId}/feedback";

        async Task<string?> RatingAsync()
        {
            var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", ct);
            return history.EnumerateArray().Single().GetProperty("feedback").GetString();
        }

        Assert.Null(await RatingAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await tenant.Client.PutAsJsonAsync(path, new { rating = "down" }, ct)).StatusCode);
        Assert.Equal("down", await RatingAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await tenant.Client.PutAsJsonAsync(path, new { rating = (string?)null }, ct)).StatusCode);
        Assert.Null(await RatingAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.Client.PutAsJsonAsync(path, new { rating = "great" }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await tenant.Client.PutAsJsonAsync($"/api/lari/sessions/{sessionId}/runs/{Guid.NewGuid()}/feedback", new { rating = "up" }, ct)).StatusCode);
    }

    /// <summary>Pinned conversations lead the list, archived ones leave it, and every paging style sees the same order.</summary>
    [Fact]
    public async Task TheSessionList_PutsPinnedFirst_HidesArchived_AndPagesInThatOrder()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var ids = new List<string>();
        for (var index = 0; index < 5; index++)
        {
            var created = await tenant.Client.PostAsJsonAsync("/api/lari/sessions", new { title = $"c{index}" }, ct);
            ids.Add((await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!);
            await Task.Delay(5, ct);
        }

        (await tenant.Client.PatchAsJsonAsync($"/api/lari/sessions/{ids[0]}", new { pinned = true }, ct)).EnsureSuccessStatusCode();
        (await tenant.Client.PatchAsJsonAsync($"/api/lari/sessions/{ids[1]}", new { pinned = true }, ct)).EnsureSuccessStatusCode();
        (await tenant.Client.PatchAsJsonAsync($"/api/lari/sessions/{ids[3]}", new { archived = true }, ct)).EnsureSuccessStatusCode();

        async Task<(string[] Titles, HttpResponseMessage Response)> ListAsync(string query)
        {
            var response = await tenant.Client.GetAsync($"/api/lari/sessions{query}", ct);
            response.EnsureSuccessStatusCode();
            var items = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray();
            return (items.Select(item => item.GetProperty("title").GetString()!).ToArray(), response);
        }

        Assert.Equal(["c1", "c0", "c4", "c2"], (await ListAsync("")).Titles);
        Assert.Equal(["c3"], (await ListAsync("?archived=true")).Titles);

        var walked = new List<string>();
        var query = "?limit=1";
        for (var guard = 0; guard < 10; guard++)
        {
            var (titles, response) = await ListAsync(query);
            walked.AddRange(titles);
            if (!response.Headers.TryGetValues("X-Lari-Next-Cursor", out var next)) break;
            query = $"?limit=1&cursor={Uri.EscapeDataString(next.Single())}";
        }

        Assert.Equal(["c1", "c0", "c4", "c2"], walked);
        Assert.Equal(["c0", "c4"], (await ListAsync("?limit=2&offset=1")).Titles);

        Assert.Equal(HttpStatusCode.BadRequest, (await tenant.Client.PatchAsJsonAsync($"/api/lari/sessions/{ids[0]}", new { }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await tenant.Client.PatchAsJsonAsync($"/api/lari/sessions/{ids[0]}", new { pinned = true, archived = true }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await tenant.Client.PatchAsJsonAsync($"/api/lari/sessions/{Guid.NewGuid()}", new { pinned = true }, ct)).StatusCode);
    }
}

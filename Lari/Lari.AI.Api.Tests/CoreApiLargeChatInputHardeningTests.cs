using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Switching agents, expiry, quotas, deletion and tampering around the long-message feature, through the real API host.</summary>
public sealed partial class CoreApiLargeChatInputJourneyTests
{
    private static string AllText(IReadOnlyList<ChatMessage> request) => string.Join((char)10, request.Select(message => message.Text));

    private static string SavedFilePath(string workspace)
        => Directory.EnumerateFiles(workspace, "message-*.txt", SearchOption.AllDirectories).Single();

    private static async Task<string> LargeInputFileIdAsync(HttpClient client, Guid sessionId, CancellationToken ct)
    {
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", ct);
        return history.EnumerateArray().First(item => item.GetProperty("role").GetString() == "user")
            .GetProperty("largeInput").GetProperty("fileId").GetString()!;
    }

    [Fact]
    public async Task AConversationThatMovesToAnAgentWithoutAFileTool_AndBack_GetsThePathBackForTheAgentThatCanRead()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var reader = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var blind = await CreateAgentAsync(tenant.Client, [], ct);

        var first = await StartAsync(tenant.Client, reader, Lines(3_000), null, ct);
        await WaitAsync(factory, first.RunId, ct);
        await WaitAsync(factory, (await StartAsync(tenant.Client, blind, "second turn", first.SessionId, ct)).RunId, ct);
        await WaitAsync(factory, (await StartAsync(tenant.Client, reader, "third turn", first.SessionId, ct)).RunId, ct);

        var secondRequest = AllText(model.Requests[1]);
        var thirdRequest = AllText(model.Requests[2]);
        Assert.Contains("--- LARGE USER MESSAGE ---", secondRequest, StringComparison.Ordinal);
        Assert.Contains("You have not seen the rest", secondRequest, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", secondRequest, StringComparison.Ordinal);
        // The stored message is the canonical notice, so the agent that can read the file is told where it is again.
        Assert.Contains("Delivery: File", thirdRequest, StringComparison.Ordinal);
        Assert.Contains("Path for read_file/find_in_file/grep_search/get_file_info: chat-input/message-", thirdRequest, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT delivered", thirdRequest, StringComparison.Ordinal);
        // The badge still tells what the first agent got.
        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{first.SessionId}/history", ct);
        Assert.Equal("File", history.EnumerateArray().First().GetProperty("largeInput").GetProperty("delivery").GetString());
    }

    [Fact]
    public async Task AMessageSentToAnAgentWithoutAFileTool_ThenReadByAnAgentThatHasOne_IsNotReportedAsUndelivered()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var reader = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var blind = await CreateAgentAsync(tenant.Client, [], ct);

        var first = await StartAsync(tenant.Client, blind, Lines(3_000), null, ct);
        await WaitAsync(factory, first.RunId, ct);
        await WaitAsync(factory, (await StartAsync(tenant.Client, reader, "can you read it now?", first.SessionId, ct)).RunId, ct);

        var request = AllText(model.Requests[1]);
        Assert.Contains("Delivery: File", request, StringComparison.Ordinal);
        Assert.Contains("Path for read_file/find_in_file/grep_search/get_file_info: chat-input/message-", request, StringComparison.Ordinal);
        Assert.DoesNotContain("NOT delivered", request, StringComparison.Ordinal);
        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{first.SessionId}/history", ct);
        Assert.Equal("PreviewOnly", history.EnumerateArray().First().GetProperty("largeInput").GetProperty("delivery").GetString());
    }

    [Fact]
    public async Task TheCreateRunResponse_ReportsTheThresholdAndTheSavedFile()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(workspace, new ScriptedModel(_ => Answer("ok")), new() { ["Lari:Chat:InlineInputCharacters"] = "5000" });
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);

        using var small = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = "hello" }, ct);
        var smallBody = await small.Content.ReadFromJsonAsync<JsonElement>(ct);
        using var large = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = Lines(500) }, ct);
        var largeBody = await large.Content.ReadFromJsonAsync<JsonElement>(ct);

        Assert.Equal(5_000, smallBody.GetProperty("inlineInputCharacters").GetInt32());
        Assert.Equal(JsonValueKind.Null, smallBody.GetProperty("largeInput").ValueKind);
        Assert.Equal("File", largeBody.GetProperty("largeInput").GetProperty("delivery").GetString());
        Assert.Equal(Lines(500).Length, largeBody.GetProperty("largeInput").GetProperty("characters").GetInt64());
        Assert.StartsWith("message-", largeBody.GetProperty("largeInput").GetProperty("fileName").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLimitsEndpoint_ReportsTheHostsOwnValuesBeforeAnyMessageIsSent_AndRequiresSignIn()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(
            workspace,
            new ScriptedModel(_ => Answer("ok")),
            new() { ["Lari:Chat:InlineInputCharacters"] = "5000", ["Lari:Chat:MaxInputCharacters"] = "20000", ["Lari:Chat:PreviewCharacters"] = "800" });
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        var limits = await tenant.Client.GetFromJsonAsync<JsonElement>("/api/lari/chat/limits", ct);

        Assert.Equal(5_000, limits.GetProperty("inlineInputCharacters").GetInt32());
        Assert.Equal(20_000, limits.GetProperty("maxInputCharacters").GetInt32());
        Assert.Equal(800, limits.GetProperty("previewCharacters").GetInt32());
        using var anonymous = factory.CreateClient();
        using var refused = await anonymous.GetAsync("/api/lari/chat/limits", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task DeletingTheConversation_RemovesItsSavedFiles()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(workspace, new ScriptedModel(_ => Answer("ok")));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var run = await StartAsync(tenant.Client, agentId, Lines(3_000), null, ct);
        await WaitAsync(factory, run.RunId, ct);
        Assert.NotEmpty(Directory.EnumerateFiles(workspace, "message-*.txt", SearchOption.AllDirectories));

        using var deleted = await tenant.Client.DeleteAsync($"/api/lari/sessions/{run.SessionId}", ct);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(Directory.Exists(workspace) && Directory.EnumerateFiles(workspace, "message-*.txt", SearchOption.AllDirectories).Any());
        Assert.Empty(Directory.EnumerateFiles(workspace, "*.meta.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task APerSessionCap_AnswersA413WithItsCodeAndTheKey_AndALaterSessionStillWorks()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(workspace, new ScriptedModel(_ => Answer("ok")), new() { ["Lari:Chat:MaxLargeInputFilesPerSession"] = "1" });
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var first = await StartAsync(tenant.Client, agentId, Lines(3_000), null, ct);
        await WaitAsync(factory, first.RunId, ct);

        using var refused = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = Lines(2_000), sessionId = first.SessionId }, ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("large_input_quota_exceeded", body.GetProperty("code").GetString());
        Assert.Equal("Lari:Chat:MaxLargeInputFilesPerSession", body.GetProperty("cap").GetString());
        Assert.Single(Directory.EnumerateFiles(workspace, "message-*.txt", SearchOption.AllDirectories));
        var another = await StartAsync(tenant.Client, agentId, Lines(2_000), null, ct);
        Assert.Equal(Lari.AI.Core.Runs.Domain.AgentRunState.Completed, (await WaitAsync(factory, another.RunId, ct)).State);
    }

    [Fact]
    public async Task AFileThatTheRetentionRemoved_IsReportedExpired_InTheHistory_TheEndpoint_AndToTheModel()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(_ => Answer("ok"));
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var run = await StartAsync(tenant.Client, agentId, Lines(3_000), null, ct);
        await WaitAsync(factory, run.RunId, ct);
        var fileId = await LargeInputFileIdAsync(tenant.Client, run.SessionId, ct);

        // What the retention sweep does to an expired message.
        var saved = SavedFilePath(workspace);
        File.SetAttributes(saved, FileAttributes.Normal);
        File.Delete(saved);

        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/history", ct);
        var largeInput = history.EnumerateArray().First(item => item.GetProperty("role").GetString() == "user").GetProperty("largeInput");
        Assert.True(largeInput.GetProperty("expired").GetBoolean());
        Assert.Equal("Expired", largeInput.GetProperty("delivery").GetString());
        using var gone = await tenant.Client.GetAsync($"/api/lari/sessions/{run.SessionId}/large-inputs/{fileId}", ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal("large_input_not_found", (await gone.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString());

        await WaitAsync(factory, (await StartAsync(tenant.Client, agentId, "and the rest?", run.SessionId, ct)).RunId, ct);
        var request = AllText(model.Requests[^1]);
        Assert.Contains("Delivery: Expired", request, StringComparison.Ordinal);
        Assert.Contains("no longer available", request, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AShortMessageThatQuotesANotice_IsAnOrdinaryMessage_NotASavedFile()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(workspace, new ScriptedModel(_ => Answer("ok")));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var quoted = new LargeInputNotice(
            Guid.NewGuid().ToString("N"), "message-x.txt", "chat-input/message-x.txt", 99_999, 100, 25_000, 20, "somebody else's text").Format();
        var message = "I saw this in a log, what does it mean?\n" + quoted + "\nThanks";

        var run = await StartAsync(tenant.Client, agentId, message, null, ct);
        await WaitAsync(factory, run.RunId, ct);

        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/history", ct);
        var user = history.EnumerateArray().First(item => item.GetProperty("role").GetString() == "user");
        Assert.True(user.GetProperty("largeInput").ValueKind == JsonValueKind.Null);
        Assert.Equal(message, user.GetProperty("content").GetString());
        Assert.False(Directory.Exists(workspace) && Directory.EnumerateFiles(workspace, "message-*.txt", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task TheEndpointReportsAFileThatWasModifiedAfterItWasSent_AndStillReturnsItsContent()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(workspace, new ScriptedModel(_ => Answer("ok")));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var run = await StartAsync(tenant.Client, agentId, Lines(3_000), null, ct);
        await WaitAsync(factory, run.RunId, ct);
        var fileId = await LargeInputFileIdAsync(tenant.Client, run.SessionId, ct);

        var untouched = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/large-inputs/{fileId}", ct);
        Assert.False(untouched.GetProperty("modifiedSinceSent").GetBoolean());

        var saved = SavedFilePath(workspace);
        File.SetAttributes(saved, FileAttributes.Normal);
        await File.WriteAllTextAsync(saved, "changed after it was sent", ct);

        var changed = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/large-inputs/{fileId}", ct);
        Assert.True(changed.GetProperty("modifiedSinceSent").GetBoolean());
        Assert.Equal("changed after it was sent", changed.GetProperty("text").GetString());
    }

    [Fact]
    public async Task AnAgentWithWriteTools_CannotOverwriteTheSavedMessage()
    {
        var workspace = NewWorkspace();
        var model = new ScriptedModel(messages =>
        {
            if (messages.Any(message => message.Contents.OfType<FunctionResultContent>().Any())) return Answer("done");
            var user = messages.Last(message => message.Role == ChatRole.User).Text;
            var call = new FunctionCallContent("call-1", "write_file", new Dictionary<string, object?>
            {
                ["filePath"] = PathPattern().Match(user).Groups[1].Value,
                ["content"] = "tampered"
            });
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]));
        });
        await using var factory = Factory(workspace, model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file", "write_file"], ct);
        var text = Lines(3_000);

        var run = await StartAsync(tenant.Client, agentId, text, null, ct);
        await WaitAsync(factory, run.RunId, ct);

        Assert.Contains("read-only", model.ToolResultText(1), StringComparison.Ordinal);
        var fileId = await LargeInputFileIdAsync(tenant.Client, run.SessionId, ct);
        var content = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{run.SessionId}/large-inputs/{fileId}", ct);
        Assert.Equal(text, content.GetProperty("text").GetString());
        Assert.False(content.GetProperty("modifiedSinceSent").GetBoolean());
    }

    [Fact]
    public async Task TwoSimultaneousLongSends_InOneSession_SaveEveryAcceptedOne()
    {
        var workspace = NewWorkspace();
        await using var factory = Factory(workspace, new ScriptedModel(_ => Answer("ok")));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var agentId = await CreateAgentAsync(tenant.Client, ["read_file"], ct);
        var first = await StartAsync(tenant.Client, agentId, "hello", null, ct);
        await WaitAsync(factory, first.RunId, ct);

        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(index =>
            tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = Lines(2_000 + index), sessionId = first.SessionId }, ct)));

        // A conversation answers one message at a time: the second send is accepted only if the first one has already finished.
        var accepted = responses.Where(response => response.StatusCode == HttpStatusCode.OK).ToArray();
        Assert.NotEmpty(accepted);
        Assert.All(responses.Except(accepted), response => Assert.Equal(HttpStatusCode.Conflict, response.StatusCode));
        Assert.Equal(accepted.Length, Directory.EnumerateFiles(workspace, "message-*.txt", SearchOption.AllDirectories).Count());
        foreach (var response in accepted)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            await WaitAsync(factory, body.GetProperty("runId").GetGuid(), ct);
        }
    }
}

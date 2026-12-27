using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>Uploaded files reach a CLI agent only through its profile, copied read-only and listed with their hashes.</summary>
public sealed class CliAttachmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-att-" + Guid.NewGuid().ToString("N"));
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeFiles : IAgentFileStore
    {
        public Dictionary<string, (string Tenant, string User, string Name, byte[] Bytes)> Items { get; } = [];

        public Task<AgentFileReference?> GetAsync(string fileId, string tenantId, string userId, CancellationToken cancellationToken = default, string? sessionId = null) =>
            Task.FromResult(Items.TryGetValue(fileId, out var item) && item.Tenant == tenantId && item.User == userId
                ? new AgentFileReference(fileId, item.Name, "text/plain", "x", item.Bytes.Length, 1, DateTimeOffset.UtcNow)
                : null);

        public Task<Stream?> OpenReadAsync(string fileId, string tenantId, string userId, CancellationToken cancellationToken = default, string? sessionId = null) =>
            Task.FromResult<Stream?>(Items.TryGetValue(fileId, out var item) && item.Tenant == tenantId && item.User == userId
                ? new MemoryStream(item.Bytes) : null);

        public Task<AgentFileReference> SaveAsync(Stream content, string fileName, string? contentType, string tenantId, string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentFileReference?> AttachToSessionAsync(string fileId, string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AgentFileReference?> UpdateLineCountAsync(string fileId, string tenantId, string userId, long lineCount, CancellationToken cancellationToken = default, string? sessionId = null) => throw new NotSupportedException();
        public Task<AgentFileReference?> SaveReadableContentAsync(string fileId, string tenantId, string userId, string content, CancellationToken cancellationToken = default, string? sessionId = null) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string fileId, string tenantId, string userId, CancellationToken cancellationToken = default, string? sessionId = null) => throw new NotSupportedException();
        public Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private CliAgentOptions Options(bool attachments, Action<CliAttachmentOptions>? tune = null)
    {
        var profile = new CliProfileOptions
        {
            Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = Exe,
            Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "secret-key", Models = ["m1"] }],
            Workspace = new CliWorkspaceOptions { Enabled = true }
        };
        if (attachments)
        {
            profile.Attachments.Enabled = true;
            tune?.Invoke(profile.Attachments);
        }
        return new CliAgentOptions { Enabled = true, WorkspaceRoot = _root, Profiles = [profile] };
    }

    private static AgentExecutionContext Context(params string[] fileIds) =>
        new(AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1"
        }, new AgentRunRequest(AgentId.Create(), "hello") { TenantId = "t", UserId = "u1", SessionId = "s1", AttachmentFileIds = fileIds },
        AgentRunId.Create(), RuntimeLimits.Default) { ToolGateway = new CliAllowedWorkspaceGateway() };

    private static Task<CliExecutionPlan> Plan(CliAgentOptions options, FakeFiles files, params string[] ids) =>
        new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, null, null, files))
            .ResolveAsync(Context(ids), TestContext.Current.CancellationToken).AsTask();

    private static FakeFiles Files(string name = "notes.txt", string content = "hello notes", string user = "u1") =>
        new() { Items = { ["f1"] = ("t", user, name, System.Text.Encoding.UTF8.GetBytes(content)) } };

    [Fact]
    public async Task AttachmentIsCopiedAndListedWithItsHash()
    {
        var plan = await Plan(Options(true), Files(), "f1");

        var copy = Path.Combine(plan.WorkingDirectory, "attachments", "01-notes.txt");
        Assert.Equal("hello notes", File.ReadAllText(copy));
        var instructions = File.ReadAllText(Path.Combine(plan.WorkingDirectory, "AGENTS.md"));
        Assert.Contains("attachments/01-notes.txt", instructions);
        Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("hello notes"u8.ToArray()))[..16], instructions);
        await plan.Cleanup!();
        Assert.False(Directory.Exists(plan.WorkingDirectory));
    }

    [Fact]
    public async Task UpperCaseConfiguredAndUpperCaseFileNamesMatch()
    {
        var plan = await Plan(Options(true, a => a.AllowedExtensions = [".TXT"]), Files("NOTES.TXT"), "f1");

        Assert.True(File.Exists(Path.Combine(plan.WorkingDirectory, "attachments", "01-NOTES.TXT")));
        await plan.Cleanup!();
    }

    [Fact]
    public async Task ANarrowedExtensionListRefusesOtherTypes()
    {
        var failure = await Assert.ThrowsAsync<LariException>(() =>
            Plan(Options(true, a => a.AllowedExtensions = [".md"]), Files("notes.txt"), "f1"));

        Assert.Contains("not accepted", failure.Message);
    }

    [Fact]
    public async Task ProfileWithoutAttachmentsRejectsTheRun()
    {
        var failure = await Assert.ThrowsAsync<LariException>(() => Plan(Options(false), Files(), "f1"));
        Assert.Contains("does not accept attachments", failure.Message);
    }

    [Fact]
    public async Task AFileOfAnotherUserIsNotCopied()
    {
        var failure = await Assert.ThrowsAsync<LariException>(() => Plan(Options(true), Files(user: "someone-else"), "f1"));
        Assert.Contains("not found or is not accessible", failure.Message);
        Assert.False(Directory.Exists(_root) && Directory.EnumerateFiles(_root, "notes*", SearchOption.AllDirectories).Any());
    }

    [Theory]
    [InlineData("notes.exe", "x", "not accepted")]
    [InlineData("notes.txt", "this is longer than ten bytes", "larger")]
    public async Task LimitsAreEnforcedBeforeAnythingStarts(string name, string content, string expected)
    {
        var failure = await Assert.ThrowsAsync<LariException>(() =>
            Plan(Options(true, a => a.MaxFileBytes = 10), Files(name, content), "f1"));
        Assert.Contains(expected, failure.Message);
    }

    [Fact]
    public async Task BinaryContentAndTooManyFilesAreRefused()
    {
        var binary = Files();
        binary.Items["f1"] = ("t", "u1", "notes.txt", [1, 2, 0, 3]);
        Assert.Contains("text", (await Assert.ThrowsAsync<LariException>(() => Plan(Options(true), binary, "f1"))).Message);

        var many = Files();
        many.Items["f2"] = many.Items["f1"];
        Assert.Contains("At most 1", (await Assert.ThrowsAsync<LariException>(() =>
            Plan(Options(true, a => a.MaxFiles = 1), many, "f1", "f2"))).Message);
    }

    [Fact]
    public async Task NonUtf8TextIsRefusedAndABomIsNotCopied()
    {
        var utf16 = Files();
        utf16.Items["f1"] = ("t", "u1", "notes.txt", System.Text.Encoding.Unicode.GetBytes("hi"));
        Assert.Contains("UTF-8 text", (await Assert.ThrowsAsync<LariException>(() => Plan(Options(true), utf16, "f1"))).Message);

        var truncated = Files();
        truncated.Items["f1"] = ("t", "u1", "notes.txt", [0xE2, 0x82]);
        Assert.Contains("UTF-8 text", (await Assert.ThrowsAsync<LariException>(() => Plan(Options(true), truncated, "f1"))).Message);

        var bom = Files();
        bom.Items["f1"] = ("t", "u1", "notes.txt", [0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i']);
        var plan = await Plan(Options(true), bom, "f1");
        Assert.Equal("hi"u8.ToArray(), File.ReadAllBytes(Path.Combine(plan.WorkingDirectory, "attachments", "01-notes.txt")));
        Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("hi"u8.ToArray()))[..16],
            File.ReadAllText(Path.Combine(plan.WorkingDirectory, "AGENTS.md")));
        await plan.Cleanup!();
    }

    private static AgentDefinition CliAgent(string kind = AgentExecutionKinds.Codex) =>
        AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = kind, ExecutionProfileId = "p", TenantId = "t" };

    [Fact]
    public async Task ThePolicyAllowsNoAttachmentsAndEnabledProfiles()
    {
        var token = TestContext.Current.CancellationToken;
        var enabled = new CliAttachmentPolicy(Options(true));
        var disabled = new CliAttachmentPolicy(Options(false));

        Assert.Null(await disabled.CheckAsync(CliAgent(), "t", 0, false, token));
        Assert.Null(await enabled.CheckAsync(CliAgent(), "t", 1, false, token));
        Assert.Null(await disabled.CheckAsync(AgentDefinitions.CreateDefault("a", "d"), "t", 3, true, token));
    }

    [Fact]
    public async Task ThePolicyRefusesAProfileWithoutAttachmentsTooManyFilesAndInlineContent()
    {
        var token = TestContext.Current.CancellationToken;

        Assert.Contains("does not accept attachments", await new CliAttachmentPolicy(Options(false)).CheckAsync(CliAgent(), "t", 1, false, token));
        Assert.Contains("at most 1", await new CliAttachmentPolicy(Options(true, a => a.MaxFiles = 1)).CheckAsync(CliAgent(), "t", 2, false, token));
        Assert.Contains("Upload the file", await new CliAttachmentPolicy(Options(true)).CheckAsync(CliAgent(), "t", 0, true, token));
    }

    [Fact]
    public async Task TheWorkspaceGatewayNeverWritesIntoAttachments()
    {
        var workspace = Path.Combine(_root, "ws");
        Directory.CreateDirectory(Path.Combine(workspace, "attachments"));
        var gateway = new CliWorkspaceToolGateway(new CliAllowedWorkspaceGateway(), workspace, new CliWorkspaceOptions { Enabled = true }, null, "t", "u1", "s1", "profile-1\n1");

        var outcome = await gateway.CallAsync("workspace_write_file", "{\"path\":\"attachments/01-notes.txt\",\"content\":\"x\"}", CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("read-only", outcome.Text);
    }
}

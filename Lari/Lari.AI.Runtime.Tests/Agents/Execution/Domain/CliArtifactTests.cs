using System.Security.Cryptography;
using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>Files a CLI writes under <c>artifacts/</c> are collected after a successful attempt, stored, recorded and announced.</summary>
public sealed class CliArtifactTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-art-" + Guid.NewGuid().ToString("N"));
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A file store that keeps what is saved and answers reads only for the tenant and user it was saved for.</summary>
    internal sealed class FakeFiles : IAgentFileStore
    {
        public Dictionary<string, (string Tenant, string User, string Name, byte[] Bytes, string? Session)> Items { get; } = [];
        public bool FailSaves { get; set; }

        public Task<AgentFileReference> SaveAsync(Stream content, string fileName, string? contentType, string tenantId, string userId, CancellationToken cancellationToken = default)
        {
            if (FailSaves) throw new IOException("disk");
            using var memory = new MemoryStream();
            content.CopyTo(memory);
            var id = "file-" + (Items.Count + 1);
            Items[id] = (tenantId, userId, fileName, memory.ToArray(), null);
            return Task.FromResult(new AgentFileReference(id, fileName, contentType ?? "text/plain", "x", memory.Length, 1, DateTimeOffset.UtcNow));
        }

        public Task<AgentFileReference?> AttachToSessionAsync(string fileId, string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
        {
            var item = Items[fileId];
            Items[fileId] = item with { Session = sessionId };
            return Task.FromResult<AgentFileReference?>(new AgentFileReference(fileId, item.Name, "text/plain", "x", item.Bytes.Length, 1, DateTimeOffset.UtcNow));
        }

        public Task<Stream?> OpenReadAsync(string fileId, string tenantId, string userId, CancellationToken cancellationToken = default, string? sessionId = null) =>
            Task.FromResult<Stream?>(Items.TryGetValue(fileId, out var item) && item.Tenant == tenantId && item.User == userId
                ? new MemoryStream(item.Bytes) : null);

        public Task<AgentFileReference?> GetAsync(string fileId, string tenantId, string userId, CancellationToken cancellationToken = default, string? sessionId = null) => throw new NotSupportedException();
        public Task<AgentFileReference?> UpdateLineCountAsync(string fileId, string tenantId, string userId, long lineCount, CancellationToken cancellationToken = default, string? sessionId = null) => throw new NotSupportedException();
        public Task<AgentFileReference?> SaveReadableContentAsync(string fileId, string tenantId, string userId, string content, CancellationToken cancellationToken = default, string? sessionId = null) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string fileId, string tenantId, string userId, CancellationToken cancellationToken = default, string? sessionId = null) => throw new NotSupportedException();
        public Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private string Workspace()
    {
        var workspace = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(workspace, "artifacts"));
        return workspace;
    }

    private static void Write(string workspace, string relative, string content) =>
        File.WriteAllBytes(Path.Combine(workspace, relative.Replace('/', Path.DirectorySeparatorChar)), Encoding.UTF8.GetBytes(content));

    private static Task<CliArtifactCollection> Collect(string workspace, FakeFiles files, Action<CliArtifactOptions>? tune = null, string? session = "s1")
    {
        var options = new CliArtifactOptions { Enabled = true };
        tune?.Invoke(options);
        return CliArtifactCollector.CollectAsync(files, options, workspace, "t", "u1", session, TestContext.Current.CancellationToken);
    }

    // --- the collector ---

    [Fact]
    public async Task AFileIsStoredForTheRunsTenantAndUserAttachedToTheSessionAndListedWithItsSizeAndHash()
    {
        var workspace = Workspace();
        Write(workspace, "artifacts/report.md", "# Report");
        var files = new FakeFiles();

        var result = await Collect(workspace, files);

        var file = Assert.Single(result.Files);
        Assert.Empty(result.Skipped);
        Assert.Equal("report.md", file.Name);
        Assert.Equal("artifacts/report.md", file.Path);
        Assert.Equal(8, file.Bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData("# Report"u8.ToArray())), file.Sha256);
        var stored = files.Items[file.FileId];
        Assert.Equal(("t", "u1", "report.md"), (stored.Tenant, stored.User, stored.Name));
        Assert.Equal("s1", stored.Session);
        Assert.Equal("# Report", Encoding.UTF8.GetString(stored.Bytes));
    }

    [Fact]
    public async Task EveryFileThatIsNotKeptIsListedWithAReasonAndNothingIsStoredForIt()
    {
        var workspace = Workspace();
        Write(workspace, "artifacts/big.txt", new string('x', 50));
        Write(workspace, "artifacts/tool.exe", "MZ");
        File.WriteAllBytes(Path.Combine(workspace, "artifacts", "binary.txt"), [1, 2, 0, 3]);
        Write(workspace, "artifacts/ok.txt", "fine");
        var files = new FakeFiles();

        var result = await Collect(workspace, files, o => { o.MaxFileBytes = 20; o.MaxTotalBytes = 100; });

        Assert.Equal(["ok.txt"], result.Files.Select(f => f.Name));
        var reasons = result.Skipped.ToDictionary(s => s.Name, s => s.Reason);
        Assert.Equal("file too large", reasons["big.txt"]);
        Assert.Equal("extension not allowed", reasons["tool.exe"]);
        Assert.Equal("not UTF-8 text", reasons["binary.txt"]);
        Assert.Single(files.Items);
    }

    [Fact]
    public async Task FilesBeyondMaxFilesAndMaxTotalBytesAreSkippedInOrder()
    {
        var workspace = Workspace();
        foreach (var name in new[] { "a", "b", "c", "d" }) Write(workspace, $"artifacts/{name}.txt", "0123456789");

        var byCount = await Collect(workspace, new FakeFiles(), o => o.MaxFiles = 2);
        Assert.Equal(["a.txt", "b.txt"], byCount.Files.Select(f => f.Name));
        Assert.All(byCount.Skipped, s => Assert.Equal("too many files", s.Reason));
        Assert.Equal(2, byCount.Skipped.Count);

        var bySize = await Collect(workspace, new FakeFiles(), o => { o.MaxFileBytes = 10; o.MaxTotalBytes = 25; });
        Assert.Equal(["a.txt", "b.txt"], bySize.Files.Select(f => f.Name));
        Assert.All(bySize.Skipped, s => Assert.Equal("total size exceeded", s.Reason));
    }

    [Fact]
    public async Task ADirectoryTooDeepIsSkippedAndTheDepthLimitKeepsThreeLevels()
    {
        var workspace = Workspace();
        Directory.CreateDirectory(Path.Combine(workspace, "artifacts", "a", "b", "c"));
        Write(workspace, "artifacts/a/b/c/deep.txt", "deep");
        Write(workspace, "artifacts/a/b/ok.txt", "ok");
        Write(workspace, "artifacts/top.txt", "top");

        var result = await Collect(workspace, new FakeFiles());

        Assert.Equal(["a/b/ok.txt", "top.txt"], result.Files.Select(f => f.Name));
        Assert.Contains(result.Skipped, s => s.Name == "a/b/c/" && s.Reason == "too deep");
    }

    [Fact]
    public async Task ALinkedDirectoryIsNeverEnteredAndALinkedFileIsNeverRead()
    {
        var workspace = Workspace();
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        var dirLink = Path.Combine(workspace, "artifacts", "linkdir");
        // A junction needs no privilege on Windows; elsewhere a symbolic link does not either.
        var directoryLinked = TryLinkDirectory(dirLink, outside);
        var fileLink = Path.Combine(workspace, "artifacts", "link.txt");
        var fileLinked = false;
        try { File.CreateSymbolicLink(fileLink, Path.Combine(outside, "secret.txt")); fileLinked = true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
        if (!directoryLinked && !fileLinked) Assert.Skip("Links cannot be created here.");
        Write(workspace, "artifacts/ok.txt", "ok");
        var files = new FakeFiles();

        var result = await Collect(workspace, files);

        Assert.Equal(["ok.txt"], result.Files.Select(f => f.Name));
        if (directoryLinked) Assert.Contains(result.Skipped, s => s.Name == "linkdir/" && s.Reason == "link");
        if (fileLinked) Assert.Contains(result.Skipped, s => s.Name == "link.txt" && s.Reason == "link");
        Assert.DoesNotContain(files.Items.Values, item => Encoding.UTF8.GetString(item.Bytes) == "secret");
    }

    private static bool TryLinkDirectory(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.WaitForExit(10_000);
            return Directory.Exists(link) && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("session-1")]
    public async Task TheRealLocalFileStoreReadsBackWhatWasCollectedForTheRecordedOwnerAndSession(string? session)
    {
        var directory = Path.Combine(_root, "files");
        Directory.CreateDirectory(directory);
        var store = new LocalAgentFileStore(directory);
        var workspace = Workspace();
        Write(workspace, "artifacts/report.md", "# Report");

        var result = await CliArtifactCollector.CollectAsync(
            store, new CliArtifactOptions { Enabled = true }, workspace, "t", "u1", session, TestContext.Current.CancellationToken);

        var file = Assert.Single(result.Files);
        // Exactly what the download route does with the stored record: the recorded tenant, owner and session.
        await using var read = await store.OpenReadAsync(file.FileId, "t", "u1", TestContext.Current.CancellationToken, session);
        Assert.NotNull(read);
        using (var reader = new StreamReader(read)) Assert.Equal("# Report", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.Null(await store.OpenReadAsync(file.FileId, "t", "u2", TestContext.Current.CancellationToken, session));
        Assert.Null(await store.OpenReadAsync(file.FileId, "t2", "u1", TestContext.Current.CancellationToken, session));
    }

    [Fact]
    public async Task AStoreFailureSkipsTheFileInsteadOfFailingTheCollection()
    {
        var workspace = Workspace();
        Write(workspace, "artifacts/a.txt", "x");

        var result = await Collect(workspace, new FakeFiles { FailSaves = true });

        Assert.Empty(result.Files);
        Assert.Equal("could not be stored", Assert.Single(result.Skipped).Reason);
    }

    // --- the workspace gateway: where the CLI may write ---

    private async Task<AgentToolCallOutcome> WriteThroughGateway(string workspace, string path, bool artifactsEnabled)
    {
        var gateway = new CliWorkspaceToolGateway(new CliAllowedWorkspaceGateway(), workspace, new CliWorkspaceOptions { Enabled = true, ApprovalRequired = [] }, null,
            "t", "u1", "s1", "scope", artifactsEnabled: artifactsEnabled);
        return await gateway.CallAsync("workspace_write_file", System.Text.Json.JsonSerializer.Serialize(new { path, content = "x" }), CancellationToken.None);
    }

    [Fact]
    public async Task TheArtifactsDirectoryIsWritableOnlyWhenTheProfileCollectsArtifacts()
    {
        var workspace = Workspace();

        Assert.False((await WriteThroughGateway(workspace, "artifacts/report.md", artifactsEnabled: true)).IsError);
        Assert.True(File.Exists(Path.Combine(workspace, "artifacts", "report.md")));

        var refused = await WriteThroughGateway(workspace, "artifacts/other.md", artifactsEnabled: false);
        Assert.True(refused.IsError);
        Assert.Contains("reserved", refused.Text);
        Assert.False(File.Exists(Path.Combine(workspace, "artifacts", "other.md")));
        Assert.True((await WriteThroughGateway(workspace, "ARTIFACTS/x.md", artifactsEnabled: false)).IsError);
        // The directory name itself is never a file, and the attachments ban is unchanged.
        Assert.True((await WriteThroughGateway(workspace, "artifacts", artifactsEnabled: true)).IsError);
        Assert.True((await WriteThroughGateway(workspace, "attachments/x.txt", artifactsEnabled: true)).IsError);
        Assert.False((await WriteThroughGateway(workspace, "notes/x.txt", artifactsEnabled: false)).IsError);
    }

    // --- options ---

    [Fact]
    public void ArtifactsNeedTheWorkspaceToolsAndSaneLimitsAndTheListReplacesTheDefault()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Artifacts:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Artifacts:MaxFiles"] = "3",
            ["Runtime:CliAgents:Profiles:0:Artifacts:AllowedExtensions:0"] = ".md"
        }).Build();

        var options = CliAgentOptions.Load(configuration);

        Assert.Equal(3, options.Profiles[0].Artifacts.MaxFiles);
        Assert.Equal([".md"], options.Profiles[0].Artifacts.AllowedExtensions);
        options.Profiles[0].Id = "p";
        options.Profiles[0].TenantId = "t";
        options.Profiles[0].ExecutionKind = AgentExecutionKinds.Codex;
        Assert.Contains("Workspace.Enabled", Assert.Throws<InvalidOperationException>(options.Validate).Message);
        options.Profiles[0].Workspace.Enabled = true;
        options.Profiles[0].Enabled = false;
        options.Validate();
        options.Profiles[0].Artifacts.MaxTotalBytes = 1;
        Assert.Contains("limits must be positive", Assert.Throws<InvalidOperationException>(options.Validate).Message);
    }

    // --- the runtime end to end: a fake CLI process that writes into its workspace ---

    private sealed class FakeCliFactory(ICliExecutionPlanFactory inner, (string Executable, string[] Arguments) cli) : ICliExecutionPlanFactory
    {
        public async ValueTask<CliExecutionPlan> CreateAsync(AgentExecutionContext context, CliExecutionSelection selection, CancellationToken cancellationToken)
        {
            var plan = await inner.CreateAsync(context, selection, cancellationToken);
            return plan with { Executable = cli.Executable, Arguments = cli.Arguments };
        }
    }

    private const string ResultLine = "{\\\"type\\\":\\\"result\\\",\\\"subtype\\\":\\\"success\\\",\\\"result\\\":\\\"done\\\",\\\"usage\\\":{\\\"input_tokens\\\":1,\\\"output_tokens\\\":1}}";

    private static (string Executable, string[] Arguments) WritingCli(bool succeed, string fileName = "report.md") => FakeCli.Script(
        "New-Item -ItemType Directory -Force artifacts | Out-Null\n"
        + $"[IO.File]::WriteAllText((Join-Path (Get-Location) 'artifacts/{fileName}'), '# Report')\n"
        + (succeed
            ? "[Console]::Out.WriteLine('{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"done\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}')"
            : "[Console]::Error.WriteLine('boom'); exit 3"),
        "cat > /dev/null\nmkdir -p artifacts\n" + $"printf '# Report' > artifacts/{fileName}\n"
        + (succeed ? $"printf '%s\\n' \"{ResultLine}\"" : "echo boom >&2; exit 3"));

    private async Task<(List<AgentRunEvent> Events, FakeFiles Files, InMemoryRunArtifactStore Store)> RunAsync(
        (string, string[]) cli, bool enabled = true, string? userId = "u1")
    {
        var token = TestContext.Current.CancellationToken;
        var options = new CliAgentOptions
        {
            Enabled = true, WorkspaceRoot = _root,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.ClaudeCode, Executable = Exe,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "k", Models = ["m1"] }],
                    Workspace = new CliWorkspaceOptions { Enabled = true },
                    Artifacts = new CliArtifactOptions { Enabled = enabled }
                }
            ]
        };
        var files = new FakeFiles();
        var factory = new FakeCliFactory(new DefaultCliExecutionPlanFactory(options, null, null, files), cli);
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.ClaudeCode,
            new CliExecutionRunner(new CliProcessSupervisor(2, TimeSpan.FromSeconds(5))),
            new CatalogCliExecutionPlanResolver(options.BuildCatalog(), factory, options));
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1"
        };
        registry.Register(agent);
        var store = new InMemoryRunArtifactStore();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(), runStore: new InMemoryRunStore(),
            executionBackends: [backend], artifactStore: store);
        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t", UserId = userId ?? string.Empty }, token)
            .ToListAsync(cancellationToken: token);
        return (events, files, store);
    }

    [Fact]
    public async Task ASuccessfulAttemptPublishesOneArtifactEventAndRecordsTheFileForTheRun()
    {
        var (events, files, store) = await RunAsync(WritingCli(succeed: true));

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var produced = Assert.Single(events, e => e.Type == AgentRunEventType.ArtifactProduced);
        var json = System.Text.Json.JsonSerializer.Serialize(produced.Data);
        var hash = Convert.ToHexString(SHA256.HashData("# Report"u8.ToArray()));
        Assert.Contains("\"workspacePath\":\"artifacts/report.md\"", json);
        Assert.Contains("\"bytes\":8", json);
        Assert.Contains(hash, json);
        Assert.Contains("\"skipped\":[]", json);
        var record = Assert.Single(await store.ListByRunAsync("t", events[0].RunId, TestContext.Current.CancellationToken));
        Assert.Equal(("u1", hash, 8L), (record.OwnerUserId, record.Sha256, record.Bytes));
        Assert.Equal("# Report", Encoding.UTF8.GetString(files.Items[record.FileId].Bytes));
    }

    [Fact]
    public async Task AFailedAttemptStoresNothingAndPublishesNoArtifactEvent()
    {
        var (events, files, store) = await RunAsync(WritingCli(succeed: false));

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ArtifactProduced);
        Assert.Empty(files.Items);
        Assert.Empty(await store.ListByRunAsync("t", events[0].RunId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WithArtifactsDisabledNothingIsCollectedEvenWhenFilesExist()
    {
        var (events, files, _) = await RunAsync(WritingCli(succeed: true), enabled: false);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ArtifactProduced);
        Assert.Empty(files.Items);
    }

    [Fact]
    public async Task AFileThatIsNotKeptIsReportedInTheEventAsSkippedWithItsReason()
    {
        var (events, files, _) = await RunAsync(WritingCli(succeed: true, "page.html"));

        var produced = Assert.Single(events, e => e.Type == AgentRunEventType.ArtifactProduced);
        var json = System.Text.Json.JsonSerializer.Serialize(produced.Data);
        Assert.Contains("\"files\":[]", json);
        Assert.Contains("\"name\":\"page.html\",\"reason\":\"extension not allowed\"", json);
        Assert.Empty(files.Items);
    }
}

using Lari.AI.Runtime.Security;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tests.Tools.Pipeline;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Pipeline;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.BuiltIn;

/// <summary>
/// A built-in tool reports an expected failure by throwing <see cref="ToolExecutionException"/>. These tests check what the
/// tool pipeline then reports: an error result with a stable code and the tool's short message, not a successful call whose
/// text happens to start with "Error".
/// </summary>
public sealed class BuiltInToolFailureTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public BuiltInToolFailureTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private async Task<ToolCallResult> RunAsync(string toolName, string arguments)
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new FileSystemTools(_root), cancellationToken: Ct);
        await registry.RegisterAsync(new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient())), cancellationToken: Ct);
        var pipeline = TestToolPipelines.Create(new DefaultToolInvoker(registry), registry);
        var request = new ToolCallRequest(
            new ToolInvocationContext("call-1", toolName, arguments, AgentRunId.Create(), "tenant-a"),
            ToolCallOrigin.ModelLoop);
        var prepared = await pipeline.PrepareAsync(request, Ct);
        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
        return await pipeline.InvokeAsync(prepared, Ct);
    }

    [Fact]
    public async Task ReadFile_MissingFile_IsAnErrorResultWithACode()
    {
        var outcome = await RunAsync("read_file", """{"filePath":"does-not-exist-rt.txt"}""");

        Assert.Equal(ToolCallStatus.Completed, outcome.Status);
        Assert.True(outcome.Result.IsError);
        Assert.Equal(ToolErrorCodes.NotFound, outcome.Result.ErrorCode);
        Assert.False(outcome.Result.IsRetryable);
        Assert.Equal("Error: File not found at does-not-exist-rt.txt", outcome.Result.Response);
    }

    [Fact]
    public async Task ReadFile_PathOutsideTheWorkspace_IsAnAccessDeniedError_WithoutHostPaths()
    {
        var outcome = await RunAsync("read_file", """{"filePath":"../secret.txt"}""");

        Assert.True(outcome.Result.IsError);
        Assert.Equal(ToolErrorCodes.AccessDenied, outcome.Result.ErrorCode);
        Assert.StartsWith("Error: Access denied", outcome.Result.Response, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, outcome.Result.Response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" at ", outcome.Result.Response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadFile_ReversedRange_IsAnInvalidArgumentsError()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "one\ntwo\nthree", Ct);

        var outcome = await RunAsync("read_file", """{"filePath":"a.txt","startLine":3,"endLine":2}""");

        Assert.True(outcome.Result.IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, outcome.Result.ErrorCode);
    }

    [Fact]
    public async Task ReadFile_ExistingFile_IsStillASuccess()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "one\ntwo", Ct);

        var outcome = await RunAsync("read_file", """{"filePath":"a.txt"}""");

        Assert.False(outcome.Result.IsError);
        Assert.Null(outcome.Result.ErrorCode);
        Assert.Contains("one", outcome.Result.Response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchUrlContent_InvalidUrl_IsAnInvalidArgumentsError()
    {
        var outcome = await RunAsync("fetch_url_content", """{"url":"ftp://example.com/x"}""");

        Assert.Equal(ToolCallStatus.Completed, outcome.Status);
        Assert.True(outcome.Result.IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, outcome.Result.ErrorCode);
        Assert.Equal("Error: Invalid URL. Only http and https protocols are supported.", outcome.Result.Response);
    }

    [Fact]
    public async Task AnUnexpectedException_StillTakesTheGeneralFailurePath()
    {
        // A tool that throws something other than ToolExecutionException is an unexpected failure, as before.
        var pipeline = TestToolPipelines.Create(new ThrowingInvoker());
        var request = new ToolCallRequest(
            new ToolInvocationContext("call-1", "boom", "{}", AgentRunId.Create(), "tenant-a"),
            ToolCallOrigin.ModelLoop);
        var prepared = new PreparedToolCall(request, ToolCallStatus.Ready, null, null);

        var outcome = await pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Failed, outcome.Status);
        Assert.Equal(ToolErrorCodes.ToolFailed, outcome.Result.ErrorCode);
    }

    private sealed class ThrowingInvoker : Lari.AI.Core.Tools.Ports.IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("unexpected");
    }
}

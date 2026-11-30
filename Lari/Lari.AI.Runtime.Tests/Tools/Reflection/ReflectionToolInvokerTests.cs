using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using System.ComponentModel;
using System.Globalization;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Reflection;

/// <summary>
/// Regression: models frequently emit numeric/boolean tool arguments as JSON strings
/// (e.g. <c>"limit": "20"</c> instead of <c>"limit": 20</c>). <see cref="ReflectionToolInvoker"/>
/// used to call <c>JsonElement.GetInt32()</c>/<c>GetBoolean()</c>/etc. directly, which throws
/// <see cref="InvalidOperationException"/> when the element's actual kind is String, crashing the
/// tool call instead of coercing it.
/// </summary>
public sealed class ReflectionToolInvokerTests
{
    private static async Task<string> InvokeAsync(string arguments)
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new StringlyTypedArgsTool(), cancellationToken: TestContext.Current.CancellationToken);
        var invoker = new ReflectionToolInvoker(registry);

        var context = new ToolInvocationContext(
            "call-1",
            "stringly_typed_args",
            arguments,
            AgentRunId.Create(),
            "tenant-a");

        var result = await invoker.InvokeAsync(context, TestContext.Current.CancellationToken);
        return result.Response;
    }

    [Fact]
    public async Task InvokeAsync_CoercesStringifiedIntArgument()
    {
        var output = await InvokeAsync("""{"limit":"20"}""");
        Assert.Equal("limit=20;flag=False;ratio=0", output);
    }

    [Fact]
    public async Task InvokeAsync_CoercesStringifiedBoolAndDoubleArguments()
    {
        var output = await InvokeAsync("""{"limit":5,"flag":"true","ratio":"1.5"}""");
        Assert.Equal("limit=5;flag=True;ratio=1.5", output);
    }

    [Fact]
    public async Task InvokeAsync_CoercesStringifiedNullableIntArgument()
    {
        var output = await InvokeAsync("""{"limit":1,"durationMinutes":"45"}""");
        Assert.Equal("limit=1;flag=False;ratio=0;duration=45", output);
    }

    [Fact]
    public async Task InvokeAsync_AcceptsNativeJsonTypesUnchanged()
    {
        var output = await InvokeAsync("""{"limit":20,"flag":true,"ratio":1.5}""");
        Assert.Equal("limit=20;flag=True;ratio=1.5", output);
    }

    [Fact]
    public async Task InvokeAsync_TreatsArgumentNamesAsCaseInsensitive()
    {
        var output = await InvokeAsync("""{"LIMIT":"20","FLAG":true,"RATIO":1.5}""");
        Assert.Equal("limit=20;flag=True;ratio=1.5", output);
    }

    private sealed class StringlyTypedArgsTool
    {
        [LariTool("stringly_typed_args")]
        [Description("Echoes its arguments back for assertion.")]
        public string Echo(int limit, bool flag = false, double ratio = 0, int? durationMinutes = null)
            => durationMinutes is null
                ? $"limit={limit.ToString(CultureInfo.InvariantCulture)};flag={flag};ratio={ratio.ToString(CultureInfo.InvariantCulture)}"
                : $"limit={limit.ToString(CultureInfo.InvariantCulture)};flag={flag};ratio={ratio.ToString(CultureInfo.InvariantCulture)};duration={durationMinutes}";
    }

    private static async Task<string> InvokeShapeAsync(string toolName, string arguments = "{}")
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new ReturnShapesTool(), cancellationToken: TestContext.Current.CancellationToken);
        var invoker = new ReflectionToolInvoker(registry);
        var context = new ToolInvocationContext("call-1", toolName, arguments, AgentRunId.Create(), "tenant-a");
        var result = await invoker.InvokeAsync(context, TestContext.Current.CancellationToken);
        return result.Response;
    }

    [Fact]
    public async Task ValueTaskOfString_ReturnsTheString()
        => Assert.Equal("hi", await InvokeShapeAsync("value_task_string"));

    [Fact]
    public async Task PlainTask_ReturnsEmpty()
        => Assert.Equal(string.Empty, await InvokeShapeAsync("plain_task"));

    [Fact]
    public async Task PlainValueTask_ReturnsEmpty()
        => Assert.Equal(string.Empty, await InvokeShapeAsync("plain_value_task"));

    [Fact]
    public async Task Record_ReturnsJson()
        => Assert.Equal("""{"X":1,"Y":2}""", await InvokeShapeAsync("record_point"));

    [Fact]
    public async Task TaskOfRecord_ReturnsJson()
        => Assert.Equal("""{"X":1,"Y":2}""", await InvokeShapeAsync("task_record_point"));

    [Fact]
    public async Task Int_ReturnsInvariantText()
        => Assert.Equal("42", await InvokeShapeAsync("int_value"));

    [Fact]
    public async Task Null_ReturnsEmpty()
        => Assert.Equal(string.Empty, await InvokeShapeAsync("null_value"));

    [Fact]
    public async Task SynchronousThrow_SurfacesTheToolsOwnException()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeShapeAsync("sync_throw"));
        Assert.Equal("boom", exception.Message);
    }

    [Fact]
    public async Task UnknownArgument_IsRejected()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => InvokeShapeAsync("with_limit", """{"limit":1,"limitt":2}"""));
        Assert.Contains("limitt", exception.Message, StringComparison.Ordinal);
    }

    public sealed record Point(int X, int Y);

    private sealed class ReturnShapesTool
    {
        [LariTool("value_task_string")]
        public ValueTask<string> ValueTaskString() => ValueTask.FromResult("hi");

        [LariTool("plain_task")]
        public async Task PlainTask() => await Task.Yield();

        [LariTool("plain_value_task")]
        public async ValueTask PlainValueTask() => await Task.Yield();

        [LariTool("record_point")]
        public Point RecordPoint() => new(1, 2);

        [LariTool("task_record_point")]
        public Task<Point> TaskRecordPoint() => Task.FromResult(new Point(1, 2));

        [LariTool("int_value")]
        public int IntValue() => 42;

        [LariTool("null_value")]
        public string? NullValue() => null;

        [LariTool("sync_throw")]
        public string SyncThrow() => throw new InvalidOperationException("boom");

        [LariTool("with_limit")]
        public string WithLimit(int limit = 0) => limit.ToString(CultureInfo.InvariantCulture);
    }
}

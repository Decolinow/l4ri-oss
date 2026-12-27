using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using System.ComponentModel;
using System.Text.Json.Serialization;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Reflection;

/// <summary>
/// The schema of a reflection tool writes every enum as its names, also inside objects and arrays. The invoker must bind
/// what that schema advertises, and still take the numeric value.
/// </summary>
public sealed class ReflectionToolEnumArgumentTests
{
    private static async Task<string> InvokeAsync(string arguments)
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new EnumArgsTool(), cancellationToken: TestContext.Current.CancellationToken);
        var invoker = new ReflectionToolInvoker(registry);
        var context = new ToolInvocationContext("call-1", "enum_args", arguments, AgentRunId.Create(), "tenant-a");
        var result = await invoker.InvokeAsync(context, TestContext.Current.CancellationToken);
        return result.Response;
    }

    [Theory]
    [InlineData("""{"claims":[{"Statement":"s","Kind":"Inference"}]}""")]
    [InlineData("""{"claims":[{"Statement":"s","Kind":"inference"}]}""")]
    [InlineData("""{"claims":[{"Statement":"s","Kind":1}]}""")]
    public async Task EnumInsideAnObjectArray_AcceptsNamesAndNumbers(string arguments)
        => Assert.Equal("s:Inference|Fact|", await InvokeAsync(arguments));

    [Theory]
    [InlineData("\"Hypothesis\"")]
    [InlineData("\"hypothesis\"")]
    [InlineData("\"2\"")]
    [InlineData("2")]
    public async Task EnumParameter_AcceptsNamesAndNumbers(string value)
        => Assert.Equal("|Hypothesis|", await InvokeAsync($$"""{"kind":{{value}}}"""));

    [Fact]
    public async Task EnumArray_AcceptsNames()
        => Assert.Equal("|Fact|Inference,Hypothesis", await InvokeAsync("""{"kinds":["Inference",2]}"""));

    public enum ClaimKind
    {
        Fact,
        Inference,
        Hypothesis
    }

    public sealed record Claim(string Statement, ClaimKind Kind);

    private sealed class EnumArgsTool
    {
        [LariTool("enum_args")]
        [Description("Echoes its enum arguments back for assertion.")]
        public string Echo(IReadOnlyList<Claim>? claims = null, ClaimKind kind = ClaimKind.Fact, IReadOnlyList<ClaimKind>? kinds = null)
            => $"{string.Join(',', (claims ?? []).Select(claim => $"{claim.Statement}:{claim.Kind}"))}|{kind}|{string.Join(',', kinds ?? [])}";
    }
}

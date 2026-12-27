using System.Diagnostics;
using Lari.AI.Runtime;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>The GenAI attributes are on the run and tool spans; the GenAI span names are opt-in.</summary>
public sealed class GenAiSpanTests
{
    [Theory]
    [InlineData(false, "AgentRun", "ToolCall")]
    [InlineData(true, "invoke_agent genai-span-agent", "execute_tool lookup")]
    public void RunAndToolSpans_CarryGenAiAttributes_AndTheNamesFollowTheSetting(bool genAiNames, string runName, string toolName)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LariDiagnostics.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        LariDiagnostics.GenAiSpanNamesOverride.Value = genAiNames;

        using var run = LariDiagnostics.StartAgentRun("genai-span-agent", "run-1");
        using var tool = LariDiagnostics.StartToolCall("lookup", "call-1");

        Assert.Equal(runName, run!.OperationName);
        Assert.Equal("invoke_agent", run.GetTagItem("gen_ai.operation.name"));
        Assert.Equal("genai-span-agent", run.GetTagItem("gen_ai.agent.name"));
        Assert.Equal(toolName, tool!.OperationName);
        Assert.Equal("execute_tool", tool.GetTagItem("gen_ai.operation.name"));
        Assert.Equal("genai-span-agent", tool.GetTagItem("gen_ai.agent.name"));
        Assert.Equal("lookup", tool.GetTagItem("gen_ai.tool.name"));
        Assert.Equal("call-1", tool.GetTagItem("gen_ai.tool.call.id"));
        Assert.Equal("lookup", tool.GetTagItem("lari.tool.name"));
    }
}

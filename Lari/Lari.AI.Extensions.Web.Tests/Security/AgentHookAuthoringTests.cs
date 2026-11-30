using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Execution;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class AgentHookAuthoringTests
{
    private static readonly ToolDescriptor SafeTool = new("safe_tool", "safe", []);
    private static readonly ToolDescriptor ApprovalTool = new("approval_tool", "needs approval", []) { RequiresApproval = true };
    private static readonly ToolDescriptor PrivilegedTool = new("privileged_tool", "privileged", []) { Risk = ToolRisk.Privileged };
    private static readonly IReadOnlyList<ToolDescriptor> Tools = [SafeTool, ApprovalTool, PrivilegedTool];

    private static SaveAgentHookRequest Tool(
        string name = "hook",
        string target = "safe_tool",
        AgentRunEventType eventType = AgentRunEventType.RunCompleted,
        string? condition = null,
        Dictionary<string, JsonElement>? arguments = null)
        => new(name, eventType, HookActionType.ExecuteTool, target, true, condition, arguments);

    private static AgentHookAuthoringResult Validate(
        IReadOnlyList<SaveAgentHookRequest>? hooks,
        HookCommandAllowlist? allowlist = null,
        HookAuthoringOptions? options = null)
        => AgentHookAuthoring.Validate(hooks, Tools, allowlist, options, "tenant-a");

    private static Dictionary<string, JsonElement> Args(string json)
        => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void ConvertsArgumentsToPlainValuesWithoutJsonElements()
    {
        var result = Validate([Tool(arguments: Args(
            """{"limit":5,"ratio":1.5,"on":true,"none":null,"text":"x","tags":["a",2],"nested":{"x":true,"deep":{"y":"z"}}}"""))]);

        Assert.True(result.IsValid, result.Error);
        var arguments = Assert.Single(result.Hooks!).Action.Arguments!;
        Assert.Equal(5L, arguments["limit"]);
        Assert.Equal(1.5d, arguments["ratio"]);
        Assert.Equal(true, arguments["on"]);
        Assert.Null(arguments["none"]);
        Assert.Equal("x", arguments["text"]);
        var tags = Assert.IsAssignableFrom<IEnumerable<object?>>(arguments["tags"]).ToArray();
        Assert.Equal(["a", 2L], tags);
        var nested = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(arguments["nested"]);
        Assert.Equal(true, nested["x"]);
        Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(nested["deep"]);
        Assert.DoesNotContain(arguments.Values, value => value is JsonElement);
    }

    [Fact]
    public void RejectsArgumentsNestedDeeperThanFiveLevelsAndLargerThanEightKiB()
    {
        // Five container levels, the top-level object counting as the first, are allowed.
        Assert.True(Validate([Tool(arguments: Args("""{"a":{"b":{"c":{"d":{"e":1}}}}}"""))]).IsValid);
        var tooDeep = Validate([Tool(arguments: Args("""{"a":{"b":{"c":{"d":{"e":{"f":1}}}}}}"""))]);
        Assert.False(tooDeep.IsValid);
        Assert.Contains("nested", tooDeep.Error);

        var big = Validate([Tool(arguments: Args($$"""{"text":"{{new string('x', 9000)}}"}"""))]);
        Assert.False(big.IsValid);
        Assert.Contains("8 KiB", big.Error);
    }

    [Fact]
    public void TheArgumentSizeLimitCountsBytesNotCharacters()
    {
        // 5000 two-byte characters are 10000 bytes: over 8 KiB although they are fewer than 8192 characters.
        var multibyte = Validate([Tool(arguments: Args($$"""{"text":"{{new string('é', 5000)}}"}"""))]);
        Assert.False(multibyte.IsValid);
        Assert.Contains("8 KiB", multibyte.Error);
    }

    [Fact]
    public void RejectsToolsThatNeedApprovalOrDoNotExist()
    {
        Assert.False(Validate([Tool(target: "approval_tool")]).IsValid);
        Assert.False(Validate([Tool(target: "privileged_tool")]).IsValid);
        Assert.False(Validate([Tool(target: "missing")]).IsValid);
        var canonical = Validate([Tool(target: "SAFE_TOOL")]);
        Assert.Equal("safe_tool", Assert.Single(canonical.Hooks!).Action.Target);
    }

    [Fact]
    public void RejectsPerDeltaEventTypesAndUndefinedEnumValues()
    {
        Assert.False(Validate([Tool(eventType: AgentRunEventType.OutputDeltaProduced)]).IsValid);
        Assert.False(Validate([Tool(eventType: AgentRunEventType.ReasoningDeltaProduced)]).IsValid);
        Assert.False(Validate([Tool(eventType: (AgentRunEventType)9999)]).IsValid);
        Assert.False(Validate([new SaveAgentHookRequest("h", AgentRunEventType.RunStarted, (HookActionType)99, "safe_tool")]).IsValid);
        Assert.True(Validate([Tool(eventType: AgentRunEventType.ToolCallCompleted)]).IsValid);
        Assert.False(AgentHookAuthoring.IsAuthorableEventType(AgentRunEventType.OutputDeltaProduced));
    }

    [Fact]
    public void EnforcesNameCountAndConditionRules()
    {
        Assert.False(Validate([Tool(name: " ")]).IsValid);
        Assert.False(Validate([Tool(name: new string('n', 101))]).IsValid);
        Assert.True(Validate([Tool(name: new string('n', 100))]).IsValid);
        Assert.False(Validate([Tool(name: "Same"), Tool(name: "same")]).IsValid);
        Assert.False(Validate(Enumerable.Range(0, 11).Select(i => Tool(name: $"h{i}")).ToArray()).IsValid);
        Assert.True(Validate(Enumerable.Range(0, 10).Select(i => Tool(name: $"h{i}")).ToArray()).IsValid);

        var bad = Validate([Tool(condition: "message ~~ 'x'")]);
        Assert.False(bad.IsValid);
        Assert.Contains("condition", bad.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(Validate([Tool(condition: new string('a', 513))]).IsValid);
        var ok = Validate([Tool(condition: "tool == 'x'")]);
        Assert.Equal("tool == 'x'", Assert.Single(ok.Hooks!).Condition);
    }

    [Fact]
    public void CommandHooksNeedAListedTenantAnAllowlistedIdAndNoArguments()
    {
        var allowlist = new HookCommandAllowlist(new Dictionary<string, string> { ["log"] = "echo secret-text" });
        var listed = new HookAuthoringOptions(["TENANT-A"]);
        SaveAgentHookRequest Command(HookActionType type, string target, Dictionary<string, JsonElement>? args = null)
            => new("cmd", AgentRunEventType.RunCompleted, type, target, true, null, args);

        var forbidden = Validate([Command(HookActionType.BashCommand, "log")], allowlist, HookAuthoringOptions.Empty);
        Assert.True(forbidden.Forbidden);
        Assert.True(Validate([Command(HookActionType.Script, "log")], allowlist, null).Forbidden);

        foreach (var type in new[] { HookActionType.BashCommand, HookActionType.Script })
        {
            var saved = Validate([Command(type, "log")], allowlist, listed);
            Assert.True(saved.IsValid, saved.Error);
            var action = Assert.Single(saved.Hooks!).Action;
            Assert.Equal("log", action.Target);
            Assert.Null(action.Arguments);
        }

        var unknown = Validate([Command(HookActionType.BashCommand, "other")], allowlist, listed);
        Assert.False(unknown.IsValid);
        Assert.False(unknown.Forbidden);
        Assert.DoesNotContain("secret-text", unknown.Error);
        Assert.False(Validate([Command(HookActionType.BashCommand, "log", Args("""{"a":1}"""))], allowlist, listed).IsValid);
        Assert.False(Validate([Command(HookActionType.BashCommand, "log")], null, listed).IsValid);
        Assert.False(Validate([Command(HookActionType.BashCommand, "echo secret-text")], allowlist, listed).IsValid);
    }

    [Fact]
    public void NullOrEmptyListMeansNoHooks()
    {
        Assert.Empty(Validate(null).Hooks!);
        Assert.Empty(Validate([]).Hooks!);
    }
}

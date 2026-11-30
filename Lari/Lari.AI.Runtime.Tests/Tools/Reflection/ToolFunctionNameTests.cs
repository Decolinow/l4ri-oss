using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Tools.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Reflection;

public sealed partial class ToolFunctionNameTests
{
    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex ProviderSafe();

    [Theory]
    [InlineData("Aten\u00e7\u00e3o ao Cliente")]
    [InlineData("Agent with a very long name that goes on and on and on and on and on and on and on")]
    [InlineData("!!!")]
    [InlineData("\u65e5\u672c\u8a9e")]
    public void DelegateFunctionName_IsProviderSafe(string agentName)
    {
        var function = new DelegateAIFunction(AgentId.Create(), agentName, "d");

        Assert.Matches(ProviderSafe(), function.Name);
    }

    [Fact]
    public void DelegateFunction_RequiresASelfContainedAssignment()
    {
        var function = new DelegateAIFunction(AgentId.Create(), "Marketing Strategist", "Creates campaign drafts.");
        var taskSchema = function.JsonSchema.GetProperty("properties").GetProperty("task");

        Assert.Contains("self-contained assignment", taskSchema.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Contains("create_campaign_draft", taskSchema.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Contains("exact names and URLs", function.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Atenção", "atencao")]
    [InlineData("Équipe", "equipe")]
    [InlineData("Atenção ao Cliente", "atencao_ao_cliente")]
    [InlineData("a   b", "a_b")]
    [InlineData("__x__", "x")]
    [InlineData("my-tool_1", "my-tool_1")]
    public void Normalize_FoldsAccentsAndCollapsesSeparators(string raw, string expected)
    {
        Assert.Equal(expected, ToolFunctionName.Normalize(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!!")]
    [InlineData("日本語")]
    public void Normalize_WithNothingUsable_BecomesTool(string raw)
    {
        Assert.Equal("tool", ToolFunctionName.Normalize(raw));
    }

    [Fact]
    public void Normalize_CutsToTheMaximumLength()
    {
        var name = ToolFunctionName.Normalize(new string('a', 200));

        Assert.Equal(64, name.Length);
    }

    [Theory]
    [InlineData("Atenção ao Cliente")]
    [InlineData("naïve café ÅÄÖ")]
    [InlineData("日本語 agent")]
    [InlineData("emoji 🙂 name")]
    [InlineData("a/b\\c.d:e")]
    public void Normalize_AlwaysMatchesTheProviderPattern(string raw)
    {
        Assert.Matches(ProviderSafe(), ToolFunctionName.Normalize("delegate_to_" + raw));
    }

    [Fact]
    public void Normalize_TrimsTheSeparatorLeftAfterTheCut()
    {
        var name = ToolFunctionName.Normalize(new string('a', 63) + " b", 64);

        Assert.False(name.EndsWith('_'));
        Assert.Matches(ProviderSafe(), name);
    }

    [Fact]
    public void MakeUnique_ReturnsTheNameWhenFree()
    {
        Assert.Equal("equipe", ToolFunctionName.MakeUnique("equipe", new HashSet<string>(), "abcdef0123456789"));
    }

    [Fact]
    public void MakeUnique_AppendsTheStartOfTheDisambiguator()
    {
        var used = new HashSet<string> { "equipe" };

        var name = ToolFunctionName.MakeUnique("equipe", used, "abcdef0123456789");

        Assert.Equal("equipe_abcdef01", name);
        Assert.Contains(name, used);
    }

    [Fact]
    public void MakeUnique_KeepsALongNameWithinTheLimit()
    {
        var used = new HashSet<string> { new string('a', 64) };

        var name = ToolFunctionName.MakeUnique(new string('a', 64), used, "abcdef0123456789");

        Assert.Equal(64, name.Length);
        Assert.EndsWith("_abcdef01", name, StringComparison.Ordinal);
        Assert.Matches(ProviderSafe(), name);
    }

    [Fact]
    public void MakeUnique_NeverReturnsAUsedName()
    {
        var used = new HashSet<string> { "equipe", "equipe_abcdef01" };

        var name = ToolFunctionName.MakeUnique("equipe", used, "abcdef0123456789");

        Assert.Equal(3, used.Count);
        Assert.DoesNotContain(name, new[] { "equipe", "equipe_abcdef01" });
    }
}

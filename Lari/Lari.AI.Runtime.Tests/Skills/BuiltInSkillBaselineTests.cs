using Lari.AI.Core.Skills.Domain;
using Lari.AI.Runtime.Skills.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Skills;

/// <summary>
/// A size baseline for the skills that ship with the host. The description of every skill bound to an agent is in each model request, so
/// growing them costs money on every turn; growing an instruction costs money on every read. A change that needs more room raises the limit here on purpose.
/// </summary>
public sealed class BuiltInSkillBaselineTests
{
    private const int MaxDescriptionCharactersEach = 220;
    private const int MaxIndexCharactersTotal = 1500;
    private const int MaxInstructionCharactersEach = 2000;

    [Fact]
    public void EveryBuiltInSkill_IsValid_HasAUniqueKeyAndIsSharedAndEnabled()
    {
        var all = BuiltInSkillDefinitions.All();

        Assert.NotEmpty(all);
        Assert.All(all, skill =>
        {
            SkillValidation.EnsureValid(skill);
            Assert.Equal(string.Empty, skill.TenantId);
            Assert.True(skill.IsEnabled);
            Assert.StartsWith("core.", skill.Key, StringComparison.Ordinal);
            Assert.NotEmpty(skill.Tags);
        });
        Assert.Equal(all.Count, all.Select(s => s.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("core.sourced-report", "search_knowledge_base")]
    [InlineData("core.table-analysis", "read_file")]
    public void TheReportAndTableSkills_ShipWithTheHost_UsingExistingTools(string key, string tool)
        => Assert.Contains(tool, Assert.Single(BuiltInSkillDefinitions.All(), skill => skill.Key == key).AllowedTools);

    [Fact]
    public void TheDescriptions_ReadAsATriggerCondition_AndStayWithinTheIndexBudget()
    {
        var all = BuiltInSkillDefinitions.All();

        Assert.All(all, skill =>
        {
            Assert.StartsWith("Use ", skill.Description, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', skill.Description);
            Assert.True(skill.Description.Length <= MaxDescriptionCharactersEach, $"{skill.Key} description is {skill.Description.Length} characters");
        });
        Assert.True(all.Sum(s => s.Description.Length) <= MaxIndexCharactersTotal, $"the index is {all.Sum(s => s.Description.Length)} characters");
    }

    [Fact]
    public void TheInstructions_StayWithinTheReadBudget_AndGrantOnlyNamedTools()
    {
        Assert.All(BuiltInSkillDefinitions.All(), skill =>
        {
            Assert.True(skill.Instructions.Length <= MaxInstructionCharactersEach, $"{skill.Key} instructions are {skill.Instructions.Length} characters");
            Assert.Equal(skill.AllowedTools.Count, skill.AllowedTools.Distinct(StringComparer.Ordinal).Count());
            Assert.All(skill.AllowedTools, tool => Assert.Matches("^[a-z][a-z0-9_]*$", tool));
        });
    }
}

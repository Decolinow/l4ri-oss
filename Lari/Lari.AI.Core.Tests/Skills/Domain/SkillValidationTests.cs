using Lari.AI.Core.Skills.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Skills.Domain;

public sealed class SkillValidationTests
{
    private static SkillDefinition Valid(string key = "finance.reconcile-bank-statement") => new()
    {
        TenantId = string.Empty,
        Key = key,
        Description = "Use when the user asks to reconcile a bank statement against invoices.",
        Instructions = "1. Ask for the period.\n2. Read the statement.\n3. Match invoices.",
    };

    [Theory]
    [InlineData("reconcile-bank-statement")]
    [InlineData("finance.reconcile_v2")]
    [InlineData("skill-v2")]
    public void EnsureValid_AcceptsCanonicalKeys(string key)
    {
        var exception = Record.Exception(() => SkillValidation.EnsureValid(Valid(key)));

        Assert.Null(exception);
    }

    [Theory]
    [InlineData("Finance.Reconcile")]
    [InlineData("skill key")]
    [InlineData("skill:key")]
    public void EnsureValid_RejectsInvalidKeys(string key)
    {
        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(Valid(key)));
    }

    [Fact]
    public void EnsureValid_RejectsEmptyDescription()
    {
        var skill = Valid() with { Description = " " };

        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
    }

    [Fact]
    public void EnsureValid_RejectsDescriptionOverBudget()
    {
        var skill = Valid() with { Description = new string('a', SkillValidation.MaxDescriptionCharacters + 1) };

        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
    }

    [Fact]
    public void EnsureValid_RejectsEmptyInstructions()
    {
        var skill = Valid() with { Instructions = " " };

        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
    }

    [Fact]
    public void EnsureValid_RejectsInstructionsOverBudget()
    {
        var skill = Valid() with { Instructions = new string('a', SkillValidation.MaxInstructionsCharacters + 1) };

        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
    }

    [Fact]
    public void EnsureValid_RejectsEmptyOwnerModule()
    {
        var skill = Valid() with { OwnerModule = " " };

        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
    }

    [Fact]
    public void EnsureValid_RejectsVersionBelowOne()
    {
        var skill = Valid() with { Version = 0 };

        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
    }

    [Fact]
    public void EnsureValid_RejectsBlankAllowedToolName()
    {
        var skill = Valid() with { AllowedTools = ["search_invoices", " "] };

        Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
    }

    [Fact]
    public void EnsureValid_AcceptsSkillWithAllowedTools()
    {
        var skill = Valid() with { AllowedTools = ["search_invoices", "read_bank_statement"] };

        var exception = Record.Exception(() => SkillValidation.EnsureValid(skill));

        Assert.Null(exception);
    }
}

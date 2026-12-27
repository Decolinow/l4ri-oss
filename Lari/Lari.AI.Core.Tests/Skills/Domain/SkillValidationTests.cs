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

public sealed class SkillValidationLimitsTests
{
    private static SkillDefinition Valid() => new()
    {
        TenantId = string.Empty,
        Key = "finance.reconcile",
        Description = "Use when the user asks to reconcile a bank statement.",
        Instructions = "1. Ask for the period.",
    };

    [Fact]
    public void ASkillAtEveryLimit_IsAccepted()
    {
        var skill = Valid() with
        {
            Key = new string('a', SkillValidation.MaxKeyCharacters),
            DisplayName = new string('d', SkillValidation.MaxDisplayNameCharacters),
            Tags = Enumerable.Range(0, SkillValidation.MaxTags).Select(i => new string('t', SkillValidation.MaxTagCharacters - 3) + i.ToString("000", System.Globalization.CultureInfo.InvariantCulture)).ToArray(),
            AllowedTools = Enumerable.Range(0, SkillValidation.MaxAllowedTools).Select(i => "tool" + i).ToArray(),
        };

        Assert.Null(Record.Exception(() => SkillValidation.EnsureValid(skill)));
    }

    public static TheoryData<SkillDefinition> TooMuch() => new()
    {
        Valid() with { Key = new string('a', SkillValidation.MaxKeyCharacters + 1) },
        Valid() with { DisplayName = new string('d', SkillValidation.MaxDisplayNameCharacters + 1) },
        Valid() with { Tags = Enumerable.Range(0, SkillValidation.MaxTags + 1).Select(i => "t" + i).ToArray() },
        Valid() with { Tags = [new string('t', SkillValidation.MaxTagCharacters + 1)] },
        Valid() with { Tags = ["ok", " "] },
        Valid() with { AllowedTools = Enumerable.Range(0, SkillValidation.MaxAllowedTools + 1).Select(i => "tool" + i).ToArray() },
        Valid() with { AllowedTools = [new string('x', SkillValidation.MaxAllowedToolCharacters + 1)] },
    };

    [Theory]
    [MemberData(nameof(TooMuch))]
    public void ASkillOverALimit_IsRefused(SkillDefinition skill)
        => Assert.Throws<ArgumentException>(() => SkillValidation.EnsureValid(skill));
}

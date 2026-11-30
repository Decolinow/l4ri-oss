using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Markdown;
using Xunit;

namespace Lari.AI.Core.Tests.Skills.Markdown;

public sealed class SkillMarkdownCodecTests
{
    private static readonly SkillMarkdownCodec Codec = new();

    private static SkillDefinition FullSkill() => new()
    {
        TenantId = string.Empty,
        Key = "finance.reconcile-bank-statement",
        DisplayName = "Reconcile Bank Statement",
        Description = "Use when the user asks to reconcile a bank statement against invoice records.",
        Instructions = "1. Ask for the statement period if not provided.\n2. Call `read_bank_statement`.\n3. Match invoices.",
        AllowedTools = ["search_invoices", "read_bank_statement"],
        Tags = ["finance", "reconciliation"],
        Version = 3,
    };

    [Fact]
    public void EncodeThenDecode_RoundTripsPortableFields()
    {
        var original = FullSkill();

        var markdown = Codec.Encode(original);
        var result = Codec.Decode(markdown);

        Assert.Empty(result.Warnings);
        Assert.Equal(original.Key, result.Skill.Key);
        Assert.Equal(original.DisplayName, result.Skill.DisplayName);
        Assert.Equal(original.Description, result.Skill.Description);
        Assert.Equal(original.Instructions, result.Skill.Instructions);
        Assert.Equal(original.AllowedTools, result.Skill.AllowedTools);
        Assert.Equal(original.Tags, result.Skill.Tags);
        Assert.Equal(original.Version, result.Skill.Version);
    }

    [Fact]
    public void EncodeThenDecode_RoundTripsSkillWithNoOptionalFields()
    {
        var original = new SkillDefinition
        {
            TenantId = string.Empty,
            Key = "minimal-skill",
            Description = "Use when the user asks for the minimal case.",
            Instructions = "Do the minimal thing.",
        };

        var result = Codec.Decode(Codec.Encode(original));

        Assert.Empty(result.Warnings);
        Assert.Equal(original.Key, result.Skill.Key);
        Assert.Equal(original.Key, result.Skill.DisplayName);
        Assert.Equal(original.Description, result.Skill.Description);
        Assert.Equal(original.Instructions, result.Skill.Instructions);
        Assert.Empty(result.Skill.AllowedTools);
        Assert.Empty(result.Skill.Tags);
        Assert.Equal(1, result.Skill.Version);
    }

    [Fact]
    public void Decode_MarksImportedSkillsWithImportedMarkdownSourceFormat()
    {
        var result = Codec.Decode(Codec.Encode(FullSkill()));

        Assert.Equal(SkillSourceFormat.ImportedMarkdown, result.Skill.SourceFormat);
    }

    [Fact]
    public void Decode_ExactMarketFormatExample_ParsesAsExpected()
    {
        const string markdown = """
            ---
            name: reconcile-bank-statement
            description: Use when the user asks to reconcile a bank statement against invoice records.
            allowed-tools:
              - search_invoices
              - read_bank_statement
            tags: [finance, reconciliation]
            version: 1
            ---

            ## Instructions

            1. Ask for the statement period if not provided.
            2. Call `read_bank_statement` for that period.
            """;

        var result = Codec.Decode(markdown);

        Assert.Empty(result.Warnings);
        Assert.Equal("reconcile-bank-statement", result.Skill.Key);
        Assert.Equal(["search_invoices", "read_bank_statement"], result.Skill.AllowedTools);
        Assert.Equal(["finance", "reconciliation"], result.Skill.Tags);
        Assert.StartsWith("## Instructions", result.Skill.Instructions);
    }

    [Fact]
    public void Decode_UnknownFrontmatterKey_ProducesWarningInsteadOfFailing()
    {
        const string markdown = """
            ---
            name: reconcile
            description: Use when reconciling.
            license: MIT
            ---
            Body text.
            """;

        var result = Codec.Decode(markdown);

        Assert.Equal("reconcile", result.Skill.Key);
        Assert.Contains(result.Warnings, w => w.Contains("license"));
    }

    [Fact]
    public void Decode_UnparsableVersion_DefaultsToOneWithWarning()
    {
        const string markdown = """
            ---
            name: reconcile
            description: Use when reconciling.
            version: not-a-number
            ---
            Body text.
            """;

        var result = Codec.Decode(markdown);

        Assert.Equal(1, result.Skill.Version);
        Assert.Contains(result.Warnings, w => w.Contains("version"));
    }

    [Fact]
    public void Decode_MissingFrontmatterBlock_Throws()
    {
        const string markdown = "Just a plain markdown body, no frontmatter.";

        Assert.Throws<SkillMarkdownFormatException>(() => Codec.Decode(markdown));
    }

    [Fact]
    public void Decode_UnclosedFrontmatterBlock_Throws()
    {
        const string markdown = """
            ---
            name: reconcile
            description: Use when reconciling.
            """;

        Assert.Throws<SkillMarkdownFormatException>(() => Codec.Decode(markdown));
    }

    [Fact]
    public void Decode_MissingRequiredNameField_Throws()
    {
        const string markdown = """
            ---
            description: Use when reconciling.
            ---
            Body text.
            """;

        Assert.Throws<SkillMarkdownFormatException>(() => Codec.Decode(markdown));
    }

    [Fact]
    public void Decode_MissingRequiredDescriptionField_Throws()
    {
        const string markdown = """
            ---
            name: reconcile
            ---
            Body text.
            """;

        Assert.Throws<SkillMarkdownFormatException>(() => Codec.Decode(markdown));
    }

    [Fact]
    public void EncodeThenDecode_PreservesDescriptionContainingAColon()
    {
        var original = FullSkill() with { Description = "Use when: the user needs reconciliation." };

        var result = Codec.Decode(Codec.Encode(original));

        Assert.Equal(original.Description, result.Skill.Description);
    }

    [Fact]
    public void EncodeThenDecode_PreservesMarkdownWhitespaceAndEscapedNewlines()
    {
        var original = FullSkill() with
        {
            Description = "Use when: the value is literal.",
            Instructions = "  indented\n\nline with a literal \\n marker  \n"
        };

        var result = Codec.Decode(Codec.Encode(original));

        Assert.Equal(original.Instructions, result.Skill.Instructions);
    }
}

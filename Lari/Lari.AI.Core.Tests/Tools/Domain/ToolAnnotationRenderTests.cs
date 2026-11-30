using System.Text.Json;
using Lari.AI.Core.Integrations.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Tools.Domain;

/// <summary>The label the runtime renders from a tool call's arguments (the same rules as the chat screen).</summary>
public sealed class ToolAnnotationRenderTests
{
    [Fact]
    public void Render_FillsPlaceholdersFromTheArguments()
    {
        var label = ToolAnnotationRules.Render(
            "Searching ${collection} for ${query} ({{limit}} results, tags ${tags}, id ${filter.id})",
            new Dictionary<string, object?>
            {
                ["collection"] = "docs",
                ["query"] = "budgets",
                ["limit"] = 5,
                ["tags"] = new[] { "a", "b" },
                ["filter"] = new Dictionary<string, object?> { ["id"] = "x1" }
            });

        Assert.Equal("Searching docs for budgets (5 results, tags a, b, id x1)", label);
    }

    [Fact]
    public void Render_WhenAPlaceholderHasNoValue_ReturnsNullInsteadOfAHalfFilledLabel()
    {
        Assert.Null(ToolAnnotationRules.Render("Searching the knowledge base for ${query}", new Dictionary<string, object?>()));
        Assert.Null(ToolAnnotationRules.Render("Searching for ${query}", new Dictionary<string, object?> { ["query"] = "  " }));
        Assert.Null(ToolAnnotationRules.Render("Searching for ${query}", new Dictionary<string, object?> { ["query"] = null }));
        Assert.Null(ToolAnnotationRules.Render("Searching for ${query}", null));
        Assert.Null(ToolAnnotationRules.Render("Searching for ${query}", JsonDocument.Parse("{\"query\":{\"nested\":1}}").RootElement));
    }

    [Fact]
    public void Render_WithoutPlaceholders_ReturnsTheTrimmedLabel_AndBlankIsNull()
    {
        Assert.Equal("Reading the clock", ToolAnnotationRules.Render("  Reading the clock ", null));
        Assert.Null(ToolAnnotationRules.Render("   ", new Dictionary<string, object?>()));
        Assert.Null(ToolAnnotationRules.Render(null, new Dictionary<string, object?>()));
    }

    [Fact]
    public void Render_StripsControlCharacters_CollapsesWhitespaceAndCapsTheLength()
    {
        var label = ToolAnnotationRules.Render("Reading ${path}", new Dictionary<string, object?> { ["path"] = "a\u0000b\n\nc" });
        Assert.Equal("Reading ab c", label);

        var capped = ToolAnnotationRules.Render("Reading ${path}", new Dictionary<string, object?> { ["path"] = new string('x', 500) });
        Assert.Equal(ToolAnnotationRules.MaxLength, capped!.Length);
    }
}

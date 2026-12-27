using System.Reflection;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.BuiltIn;

/// <summary>Every built-in tool shows a short activity label in chat while it runs; a new tool must declare one.</summary>
public sealed class BuiltInToolAnnotationTests
{
    private static IEnumerable<(MethodInfo Method, LariToolAttribute Attribute)> ProductionTools()
        => typeof(SystemTools).Assembly
            .GetTypes()
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(method => (Method: method, Attribute: method.GetCustomAttribute<LariToolAttribute>()))
            .Where(entry => entry.Attribute is not null)
            .Select(entry => (entry.Method, entry.Attribute!));

    [Fact]
    public void EveryLariToolInTheRuntimeAssemblyDeclaresAnAnnotation()
    {
        var tools = ProductionTools().ToList();
        Assert.NotEmpty(tools);

        var missing = tools
            .Where(tool => string.IsNullOrWhiteSpace(tool.Attribute.Annotation))
            .Select(tool => $"{tool.Method.DeclaringType!.FullName}.{tool.Method.Name}")
            .ToList();

        Assert.True(
            missing.Count == 0,
            "These [LariTool] methods declare no Annotation (the short activity label chat shows while the tool runs, "
            + "for example Annotation = \"Reading file ${filePath}\"): " + string.Join(", ", missing));
    }

    [Fact]
    public void TheBackgroundActionQueryToolsDeclareTheLabelsTheChatShows()
    {
        var annotations = ProductionTools()
            .Where(tool => tool.Attribute.Name is "get_background_action" or "list_background_actions")
            .ToDictionary(tool => tool.Attribute.Name!, tool => tool.Attribute.Annotation);

        Assert.Equal("Checking background action ${actionId}", annotations["get_background_action"]);
        Assert.Equal("Listing background actions", annotations["list_background_actions"]);
    }

    [Fact]
    public void AnalyzeImagesLabelNamesTheNumberOfImagesNotAComparison()
    {
        var annotation = ProductionTools().Single(tool => tool.Attribute.Name == "analyze_images").Attribute.Annotation;

        Assert.DoesNotContain("Comparing", annotation, StringComparison.Ordinal);
        Assert.Equal("Analyzing images (2)", ToolAnnotationRules.Render(annotation, new Dictionary<string, object?> { ["imageIds"] = new[] { "a", "b" } }));
        Assert.Equal("Analyzing images (1)", ToolAnnotationRules.Render(annotation, new Dictionary<string, object?> { ["imageIds"] = new[] { "a" } }));
    }

    [Fact]
    public void EveryAnnotationPlaceholderNamesAParameterOfItsMethod()
    {
        var broken = ProductionTools()
            .Select(tool => (
                tool.Method,
                Unknown: ToolAnnotationRules.PlaceholderNames(tool.Attribute.Annotation)
                    .Where(name => tool.Method.GetParameters().All(parameter =>
                        !string.Equals(parameter.Name, name.Split('.')[0], StringComparison.Ordinal)))
                    .ToList()))
            .Where(entry => entry.Unknown.Count > 0)
            .Select(entry => $"{entry.Method.DeclaringType!.FullName}.{entry.Method.Name}: {string.Join(", ", entry.Unknown)}")
            .ToList();

        Assert.True(broken.Count == 0, "Annotation placeholders without a matching parameter: " + string.Join("; ", broken));
    }
}

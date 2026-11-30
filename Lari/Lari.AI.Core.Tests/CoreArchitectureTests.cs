using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Lari.AI.Core.Tests;

public sealed class CoreArchitectureTests
{
    [Fact]
    public void Core_HasOnlyTheApprovedPackageAndNoProjectDependencies()
    {
        var project = XDocument.Load(Path.Combine(FindRoot(), "Lari", "Lari.AI.Core", "Lari.AI.Core.csproj"));
        Assert.Empty(project.Descendants("ProjectReference"));
        Assert.Equal(["Microsoft.Extensions.AI.Abstractions"],
            project.Descendants("PackageReference").Select(x => (string?)x.Attribute("Include")).OrderBy(x => x));
    }

    [Fact]
    public void ScheduledTriggerContract_RemainsInCore()
    {
        var source = File.ReadAllText(Path.Combine(FindRoot(), "Lari", "Lari.AI.Core", "Scheduling", "Ports", "IScheduledTrigger.cs"));
        Assert.Contains("namespace Lari.AI.Core.Scheduling.Ports;", source, StringComparison.Ordinal);
        Assert.Contains("interface IScheduledTrigger", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lari.AI.Core")]
    [InlineData("Lari.AI.Core.Tests")]
    public void NamespacesFollowDirectories(string projectName)
    {
        var root = Path.Combine(FindRoot(), "Lari", projectName);
        var pattern = new Regex(@"^\s*namespace\s+(?<name>[A-Za-z_][A-Za-z0-9_.]*)\s*[;{]", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                     .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            var relative = Path.GetRelativePath(root, file);
            var directory = Path.GetDirectoryName(relative);
            if (projectName == "Lari.AI.Core")
            {
                Assert.False(string.IsNullOrEmpty(directory), $"Core source at root: {relative}");
                var first = relative.Split(Path.DirectorySeparatorChar)[0];
                Assert.DoesNotContain(first, new[] { "Contracts", "Enums", "Models", "Services" });
            }
            var expected = string.IsNullOrEmpty(directory) ? projectName : $"{projectName}.{directory.Replace(Path.DirectorySeparatorChar, '.')}";
            Assert.Equal(expected, pattern.Match(File.ReadAllText(file)).Groups["name"].Value);
        }
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Lari.slnx"))) return dir.FullName;
        throw new DirectoryNotFoundException("Could not locate the Lari repository root.");
    }
}


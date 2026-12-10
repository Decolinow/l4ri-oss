using System.Xml.Linq;
using Xunit;

namespace Lari.AI.Architecture.Tests;

public sealed class RepositoryBoundaryTests
{
    [Fact]
    public void ProjectReferences_ResolveInsideTheOpenSourceCheckout()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projects = EnumerateRepositoryFiles(repositoryRoot, "*.csproj").ToArray();
        var rootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot))
            + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        Assert.NotEmpty(projects);

        foreach (var projectPath in projects)
        {
            var projectDirectory = Path.GetDirectoryName(projectPath)!;
            var project = XDocument.Load(projectPath);

            foreach (var reference in project.Descendants("ProjectReference"))
            {
                var include = (string?)reference.Attribute("Include");
                Assert.False(string.IsNullOrWhiteSpace(include), $"Missing ProjectReference Include in {projectPath}.");
                var referencePath = include ?? string.Empty;
                Assert.False(referencePath.Contains("$", StringComparison.Ordinal),
                    $"Dynamic ProjectReference cannot be checked statically: {projectPath} -> {referencePath}");

                var portableReferencePath = referencePath
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar);
                var targetPath = Path.GetFullPath(Path.Combine(projectDirectory, portableReferencePath));
                Assert.True(targetPath.StartsWith(rootPrefix, pathComparison),
                    $"ProjectReference escapes the OSS checkout: {projectPath} -> {referencePath}");
                Assert.True(File.Exists(targetPath),
                    $"ProjectReference target is missing: {projectPath} -> {referencePath}");
            }
        }
    }

    private static IEnumerable<string> EnumerateRepositoryFiles(string repositoryRoot, string pattern)
    {
        var projectsRoot = Path.Combine(repositoryRoot, "Lari");
        return Directory.EnumerateFiles(projectsRoot, pattern, SearchOption.AllDirectories)
            .Where(path => !path.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                                || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)));
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Lari.slnx"))
                && Directory.Exists(Path.Combine(directory.FullName, "Lari")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the l4ri repository root from the test output directory.");
    }
}

using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Lari.AI.Architecture.Tests;

public sealed class RepositoryBoundaryTests
{
    private const string EnterpriseRootNamespace = "Lari.AI." + "Enterprise";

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

    [Fact]
    public void ProjectAndPackageReferences_ContainNoEnterpriseModules()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projects = EnumerateRepositoryFiles(repositoryRoot, "*.csproj").ToArray();

        foreach (var projectPath in projects)
        {
            var projectName = Path.GetFileNameWithoutExtension(projectPath);
            Assert.False(projectName.Contains(EnterpriseRootNamespace, StringComparison.OrdinalIgnoreCase),
                $"Enterprise project is present in OSS: {projectPath}");

            var project = XDocument.Load(projectPath);
            foreach (var reference in project.Descendants()
                         .Where(element => element.Name.LocalName is "ProjectReference" or "PackageReference"))
            {
                var include = (string?)reference.Attribute("Include") ?? string.Empty;
                Assert.False(include.Contains(EnterpriseRootNamespace, StringComparison.OrdinalIgnoreCase),
                    $"Enterprise dependency is present in OSS: {projectPath} -> {include}");
            }
        }
    }

    [Fact]
    public void CSharpUsingsAndNamespaces_ContainNoEnterpriseModules()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projectsRoot = Path.Combine(repositoryRoot, "Lari");
        var enterpriseReference = new Regex(
            $@"\b{Regex.Escape(EnterpriseRootNamespace)}(?:\.|\b)",
            RegexOptions.CultureInvariant);

        foreach (var sourcePath in EnumerateRepositoryFiles(repositoryRoot, "*.cs"))
        {
            var source = File.ReadAllText(sourcePath);
            Assert.False(enterpriseReference.IsMatch(source),
                $"Enterprise namespace is referenced by OSS source: {Path.GetRelativePath(projectsRoot, sourcePath)}");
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

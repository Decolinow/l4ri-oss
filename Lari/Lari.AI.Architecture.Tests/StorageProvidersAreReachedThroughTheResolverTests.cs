using System.Text.RegularExpressions;
using Xunit;

namespace Lari.AI.Architecture.Tests;

/// <summary>
/// The storage layout (BasePath and tenant segment) is applied by the provider registry and the usage resolver.
/// A production class that is handed an <c>IObjectStorage</c> straight from the container would bypass it, so only
/// the storage projects (and the live-suite helper) may do that; everything else resolves per usage and tenant
/// through <c>IStorageUsageResolver</c>.
/// </summary>
public sealed partial class StorageProvidersAreReachedThroughTheResolverTests
{
    [GeneratedRegex(@"\b(class|record|struct)\s+\w+\s*\([^)]*\bIObjectStorage\b", RegexOptions.Singleline)]
    private static partial Regex PrimaryConstructorInjection();

    [GeneratedRegex(@"\b(public|internal|private|protected)\s+\w+\s*\([^)]*\bIObjectStorage\s+\w+[^)]*\)\s*(:\s*(this|base)\b|\{|=>|$)", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex ConstructorInjection();

    [GeneratedRegex(@"Get(Required)?Services?<\s*IObjectStorage\s*>|IEnumerable<\s*IObjectStorage\s*>")]
    private static partial Regex ContainerLookup();

    [Fact]
    public void ProductionCode_OutsideTheStorageProjects_DoesNotInjectIObjectStorageDirectly()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "Lari"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Path.Combine(root, "Lari"), file).Replace('\\', '/');
            var project = relative.Split('/')[0];
            if (IsExempt(project, relative))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (PrimaryConstructorInjection().IsMatch(text)
                || ConstructorInjection().IsMatch(text)
                || ContainerLookup().IsMatch(text))
            {
                offenders.Add(relative);
            }
        }

        Assert.True(
            offenders.Count == 0,
            "These production files take an IObjectStorage from the container instead of IStorageUsageResolver, " +
            "which would bypass the storage layout (BasePath and tenant segment): " + string.Join(", ", offenders));
    }

    private static bool IsExempt(string project, string relativePath)
        => project.StartsWith("Lari.AI.Storage", StringComparison.Ordinal)
           || project.EndsWith(".Tests", StringComparison.Ordinal)
           || project.Contains(".Tests.", StringComparison.Ordinal)
           || project.Equals("LiveSuiteShared", StringComparison.Ordinal)
           || relativePath.Contains("/obj/", StringComparison.Ordinal)
           || relativePath.Contains("/bin/", StringComparison.Ordinal);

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

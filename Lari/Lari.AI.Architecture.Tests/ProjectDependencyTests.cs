using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Lari.AI.Architecture.Tests;

public sealed class ProjectDependencyTests
{
    private static readonly Regex NamespacePattern = new(
        @"^\s*namespace\s+(?<namespace>[A-Za-z_][A-Za-z0-9_.]*)\s*[;{]",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly IReadOnlySet<(string Project, string Dependency)> ApprovedExceptions =
        new HashSet<(string, string)>();

    [Fact]
    public void ProductionProjectGraph_RespectsDependencyPolicy()
    {
        var projects = LoadProductionProjects();

        var violations = ProjectDependencyPolicy.FindViolations(
            projects,
            ApprovedExceptions);

        Assert.Empty(violations);
    }

    [Fact]
    public void RuntimeDependencyExceptions_AreExactAndCannotGrowSilently()
    {
        var projects = LoadProductionProjects();
        var actualExceptions = projects
            .Where(project => ProjectDependencyPolicy.IsAdapter(project.Name))
            .SelectMany(project => project.ProjectReferences.Select(
                dependency => (Project: project.Name, Dependency: dependency)))
            .Where(reference => reference.Dependency == "Lari.AI.Runtime")
            .ToHashSet();

        Assert.Equal(
            ApprovedExceptions.OrderBy(exception => exception.Project),
            actualExceptions.OrderBy(exception => exception.Project));
    }

    [Fact]
    public void Runtime_ReferencesCoreAndOnlyCoreProject()
    {
        var projects = LoadProductionProjects();
        var runtime = projects.Single(project => project.Name == "Lari.AI.Runtime");

        Assert.Equal(
            new[] { "Lari.AI.Core" },
            runtime.ProjectReferences.OrderBy(reference => reference, StringComparer.Ordinal));
    }

    [Fact]
    public void Policy_RejectsAnUnapprovedAdapterToRuntimeDependency()
    {
        ProjectDescriptor[] invalidGraph =
        [
            new("Lari.AI.Core", new HashSet<string>(), new HashSet<string>()),
            new(
                "Lari.AI.Runtime",
                new HashSet<string> { "Lari.AI.Core" },
                new HashSet<string>()),
            new(
                "Lari.AI.Persistence.Example",
                new HashSet<string> { "Lari.AI.Core", "Lari.AI.Runtime" },
                new HashSet<string>())
        ];

        var violations = ProjectDependencyPolicy.FindViolations(
            invalidGraph,
            new HashSet<(string, string)>());

        Assert.Contains(
            violations,
            violation => violation.Contains(
                "Lari.AI.Persistence.Example -> Lari.AI.Runtime",
                StringComparison.Ordinal));
    }

    [Fact]
    public void ProductionSource_DoesNotPersistClrTypeIdentity()
    {
        string[] forbiddenPatterns =
        [
            "AssemblyQualifiedName",
            "TypeNameHandling",
            "\"$type\"",
            "GetType().FullName"
        ];
        var repositoryRoot = FindRepositoryRoot();
        var productionFiles = Directory
            .EnumerateFiles(
                Path.Combine(repositoryRoot, "Lari"),
                "*.cs",
                SearchOption.AllDirectories)
            .Where(IsProductionSource)
            .ToArray();

        var violations = productionFiles
            .SelectMany(path => forbiddenPatterns
                .Where(pattern => File.ReadAllText(path).Contains(
                    pattern,
                    StringComparison.Ordinal))
                .Select(pattern => $"{Path.GetRelativePath(repositoryRoot, path)}: {pattern}"))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void ToolInvokers_AreCalledOnlyByThePipeline()
    {
        // Every tool call goes through the tool-call pipeline. A file that names the invoker contract is either the
        // contract, an implementation, the pipeline, or composition; anything else is a new call site.
        string[] allowed =
        [
            "Lari/Lari.AI.Core/Tools/Ports/IToolInvoker.cs",
            "Lari/Lari.AI.Runtime/Tools/Application/CompositeToolInvoker.cs",
            "Lari/Lari.AI.Runtime/Tools/Application/DefaultToolInvoker.cs",
            "Lari/Lari.AI.Runtime/Billing/Generation/GenerationScopedToolInvoker.cs",
            "Lari/Lari.AI.Runtime/Tools/Infrastructure/DeferredToolInvoker.cs",
            "Lari/Lari.AI.Runtime/Tools/Reflection/ReflectionToolInvoker.cs",
            "Lari/Lari.AI.Runtime/Integrations/ManagedApi/ManagedToolInvoker.cs",
            "Lari/Lari.AI.Runtime/Tools/Pipeline/DefaultToolCallPipeline.cs",
            "Lari/Lari.AI.Runtime/Tools/Pipeline/ToolCallPipelineFactory.cs",
            "Lari/Lari.AI.Runtime/DependencyInjection/CoreToolingServiceExtensions.cs",
            "Lari/Lari.AI.Runtime/Agents/Application/AgentExecutionRuntimeServiceExtensions.cs",
            "Lari/Lari.AI.Runtime/Agents/Application/InMemoryAgentRuntime.cs",
            "Lari/Lari.AI.Runtime/Agents/Application/InMemoryAgentRuntime.ToolSelection.cs"
        ];
        var repositoryRoot = FindRepositoryRoot();
        var productionFiles = Directory
            .EnumerateFiles(Path.Combine(repositoryRoot, "Lari"), "*.cs", SearchOption.AllDirectories)
            .Where(IsProductionSource)
            .ToArray();

        var violations = productionFiles
            .Where(path => File.ReadAllText(path).Contains("IToolInvoker", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(repositoryRoot, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(relative => !allowed.Contains(relative, StringComparer.Ordinal))
            .ToArray();
        Assert.Empty(violations);

        var runtimeSource = string.Concat(Directory
            .EnumerateFiles(Path.Combine(repositoryRoot, "Lari", "Lari.AI.Runtime", "Agents", "Application"), "InMemoryAgentRuntime*.cs")
            .Select(File.ReadAllText));
        Assert.DoesNotContain("_toolInvoker.InvokeAsync(", runtimeSource, StringComparison.Ordinal);

        // The admin "test this tool" endpoint runs outside the pipeline on purpose.
        var directManagedInvokers = productionFiles
            .Where(path => File.ReadAllText(path).Contains("ManagedToolInvoker _invoker", StringComparison.Ordinal))
            .Select(path => Path.GetFileName(path))
            .ToArray();
        Assert.Equal(["IntegrationsAdminController.cs"], directManagedInvokers);
    }

    [Fact]
    public void ReflectionToolDiscovery_IsAttributeAndInstanceBased()
    {
        var repositoryRoot = FindRepositoryRoot();
        var registryPath = Path.Combine(
            repositoryRoot,
            "Lari",
            "Lari.AI.Runtime",
            "Tools",
            "Infrastructure",
            "InMemory",
            "InMemoryToolRegistry.cs");
        var source = File.ReadAllText(registryPath);

        Assert.Contains("targetType.GetMethods(", source, StringComparison.Ordinal);
        Assert.Contains("GetCustomAttribute<LariToolAttribute>", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Assembly.GetTypes(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Type.GetType(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("FullName", source, StringComparison.Ordinal);
    }

    [Fact]
    public void NamespacePathRules_AreExactAndCannotGrow()
    {
        var repositoryRoot = FindRepositoryRoot();
        var inventoryPath = Path.Combine(
            repositoryRoot,
            "Lari",
            "Lari.AI.Architecture.Tests",
            "NamespacePathExceptions.txt");
        var expectedExceptions = File
            .ReadAllLines(inventoryPath)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Where(line => !line.StartsWith('#'))
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();
        var actualExceptions = new[]
            {
                FindNamespacePathExceptions(
                    repositoryRoot,
                    "Lari.AI.Runtime",
                    new HashSet<string>(StringComparer.Ordinal)
                    {
                        "Services"
                    })
            }
            .SelectMany(exceptions => exceptions)
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expectedExceptions, actualExceptions);

        string[] testProjects =
        [
            "Lari.AI.Runtime.Tests",
            "Lari.AI.ContractTests"
        ];
        var testNamespaceViolations = testProjects
            .SelectMany(projectName => FindTestNamespacePathViolations(
                repositoryRoot,
                projectName))
            .ToArray();

        Assert.Empty(testNamespaceViolations);
    }

    [Fact]
    public void ChannelContracts_ReferenceOnlyCoreAndStayOutOfRuntime()
    {
        var projects = LoadProductionProjects();

        var channelProjects = projects
            .Where(project => project.Name.StartsWith(
                "Lari.AI.Channels",
                StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(channelProjects);

        var violations = channelProjects
            .Where(project =>
            {
                var allowed = project.Name == "Lari.AI.Channels"
                    ? new HashSet<string> { "Lari.AI.Core" }
                    : new HashSet<string> { "Lari.AI.Core", "Lari.AI.Channels", "Lari.AI.Storage" };
                // The simulator plays Meta for the WhatsApp channel, so it speaks that adapter's types.
                if (project.Name == "Lari.AI.Channels.WhatsApp.Simulator")
                {
                    allowed.Add("Lari.AI.Channels.WhatsApp");
                }
                return project.ProjectReferences.Except(allowed).Count() > 0;
            })
            .Select(project =>
                $"{project.Name} references: {string.Join(", ", project.ProjectReferences)}")
            .ToArray();

        Assert.Empty(violations);

        var runtime = projects.Single(project => project.Name == "Lari.AI.Runtime");
        Assert.DoesNotContain(
            runtime.ProjectReferences,
            reference => reference.StartsWith(
                "Lari.AI.Channels",
                StringComparison.Ordinal));
    }

    [Fact]
    public void AnalyticsProjects_ReferenceOnlyCoreAndStorage_AndStayOutOfRuntime()
    {
        var projects = LoadProductionProjects();

        var analyticsProjects = projects
            .Where(project => project.Name.StartsWith("Lari.AI.Analytics.", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(analyticsProjects);
        Assert.All(analyticsProjects, project => Assert.True(ProjectDependencyPolicy.IsAdapter(project.Name)));

        var allowed = new HashSet<string> { "Lari.AI.Core", "Lari.AI.Storage" };
        var violations = analyticsProjects
            .Where(project => project.ProjectReferences.Except(allowed).Any())
            .Select(project => $"{project.Name} references: {string.Join(", ", project.ProjectReferences)}")
            .ToArray();

        Assert.Empty(violations);

        var runtime = projects.Single(project => project.Name == "Lari.AI.Runtime");
        Assert.DoesNotContain(
            runtime.ProjectReferences,
            reference => reference.StartsWith("Lari.AI.Analytics.", StringComparison.Ordinal));
    }

    [Fact]
    public void Policy_RejectsAnAnalyticsProjectThatReferencesRuntime()
    {
        ProjectDescriptor[] invalidGraph =
        [
            new("Lari.AI.Core", new HashSet<string>(), new HashSet<string>()),
            new("Lari.AI.Runtime", new HashSet<string> { "Lari.AI.Core" }, new HashSet<string>()),
            new("Lari.AI.Analytics.Parquet", new HashSet<string> { "Lari.AI.Core", "Lari.AI.Runtime" }, new HashSet<string>())
        ];

        var violations = ProjectDependencyPolicy.FindViolations(invalidGraph, new HashSet<(string, string)>());

        Assert.Contains(violations, violation => violation.Contains("Lari.AI.Analytics.Parquet -> Lari.AI.Runtime", StringComparison.Ordinal));
    }

    [Fact]
    public void SocialContracts_ReferenceOnlyCoreAndStayOutOfRuntime()
    {
        var projects = LoadProductionProjects();

        var socialProjects = projects
            .Where(project => project.Name.StartsWith("Lari.AI.Social", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(socialProjects);

        var violations = socialProjects
            .Where(project =>
            {
                var allowed = project.Name == "Lari.AI.Social"
                    ? new HashSet<string> { "Lari.AI.Core" }
                    : new HashSet<string> { "Lari.AI.Core", "Lari.AI.Social", "Lari.AI.Storage" };
                return project.ProjectReferences.Except(allowed).Any();
            })
            .Select(project => $"{project.Name} references: {string.Join(", ", project.ProjectReferences)}")
            .ToArray();

        Assert.Empty(violations);

        var runtime = projects.Single(project => project.Name == "Lari.AI.Runtime");
        Assert.DoesNotContain(
            runtime.ProjectReferences,
            reference => reference.StartsWith("Lari.AI.Social", StringComparison.Ordinal));
    }

    [Fact]
    public void IsAdapter_TreatsSocialProjectsAsAdapters()
    {
        Assert.True(ProjectDependencyPolicy.IsAdapter("Lari.AI.Social.Meta"));
    }

    [Fact]
    public void Policy_RejectsASocialAdapterToRuntimeDependency()
    {
        ProjectDescriptor[] invalidGraph =
        [
            new("Lari.AI.Core", new HashSet<string>(), new HashSet<string>()),
            new(
                "Lari.AI.Runtime",
                new HashSet<string> { "Lari.AI.Core" },
                new HashSet<string>()),
            new(
                "Lari.AI.Social.Meta",
                new HashSet<string> { "Lari.AI.Core", "Lari.AI.Runtime" },
                new HashSet<string>())
        ];

        var violations = ProjectDependencyPolicy.FindViolations(
            invalidGraph,
            new HashSet<(string, string)>());

        Assert.Contains(
            violations,
            violation => violation.Contains(
                "Lari.AI.Social.Meta -> Lari.AI.Runtime",
                StringComparison.Ordinal));
    }

    [Fact]
    public void DistributionContracts_ReferenceOnlyCoreAndStayOutOfRuntime()
    {
        // Phase 1.8 (the distribution contract): mirrors
        // ChannelContracts_ReferenceOnlyCoreAndStayOutOfRuntime above —
        // Lari.AI.Distribution is the same "provider-agnostic
        // contracts/ports, depends on Core only" shape as Lari.AI.Channels,
        // and Lari.AI.Runtime must never reference either Distribution
        // project directly (the distribution contract §2: Runtime only
        // ever sees the capability port; which implementation answers it —
        // in-process or remote-client-backed — is chosen in the
        // composition root, not by Runtime referencing Distribution).
        var projects = LoadProductionProjects();

        var distributionProjects = projects
            .Where(project => project.Name.StartsWith(
                "Lari.AI.Distribution",
                StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(distributionProjects);

        var violations = distributionProjects
            .Where(project =>
            {
                var allowed = project.Name == "Lari.AI.Distribution"
                    ? new HashSet<string> { "Lari.AI.Core" }
                    : new HashSet<string> { "Lari.AI.Core", "Lari.AI.Distribution" };
                return project.ProjectReferences.Except(allowed).Count() > 0;
            })
            .Select(project =>
                $"{project.Name} references: {string.Join(", ", project.ProjectReferences)}")
            .ToArray();

        Assert.Empty(violations);

        var runtime = projects.Single(project => project.Name == "Lari.AI.Runtime");
        Assert.DoesNotContain(
            runtime.ProjectReferences,
            reference => reference.StartsWith(
                "Lari.AI.Distribution",
                StringComparison.Ordinal));
    }

    [Fact]
    public void PersistenceProjects_DoNotReferenceStorage()
    {
        var persistenceProjects = LoadProductionProjects()
            .Where(project => project.Name.StartsWith("Lari.AI.Persistence", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(persistenceProjects);

        var violations = persistenceProjects
            .Where(project => project.ProjectReferences.Any(
                reference => reference.StartsWith("Lari.AI.Storage", StringComparison.Ordinal)))
            .Select(project =>
                $"{project.Name} references: {string.Join(", ", project.ProjectReferences.Where(r => r.StartsWith("Lari.AI.Storage", StringComparison.Ordinal)))}")
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void StorageProjects_ReferenceOnlyCoreAndStayOutOfRuntime()
    {
        var projects = LoadProductionProjects();

        var storageProjects = projects
            .Where(project => project.Name.StartsWith(
                "Lari.AI.Storage",
                StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(storageProjects);

        var violations = storageProjects
            .Where(project =>
            {
                var allowed = project.Name == "Lari.AI.Storage"
                    ? new HashSet<string> { "Lari.AI.Core" }
                    : new HashSet<string> { "Lari.AI.Core", "Lari.AI.Storage" };
                return project.ProjectReferences.Except(allowed).Count() > 0;
            })
            .Select(project =>
                $"{project.Name} references: {string.Join(", ", project.ProjectReferences)}")
            .ToArray();

        Assert.Empty(violations);

        var runtime = projects.Single(project => project.Name == "Lari.AI.Runtime");
        Assert.DoesNotContain(
            runtime.ProjectReferences,
            reference => reference.StartsWith(
                "Lari.AI.Storage",
                StringComparison.Ordinal));
    }

    private static IReadOnlyList<ProjectDescriptor> LoadProductionProjects()
    {
        var repositoryRoot = FindRepositoryRoot();
        var lariRoot = Path.Combine(repositoryRoot, "Lari");

        return Directory
            .EnumerateFiles(lariRoot, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            // This process executable is a test harness referenced by the persistence
            // integration suite. Keep it out of the production dependency graph.
            .Where(path => !Path.GetFileNameWithoutExtension(path).Equals(
                "Lari.AI.Persistence.Integration.ProcessHost",
                StringComparison.Ordinal))
            .Select(ProjectDescriptor.Load)
            .Where(project => !project.Name.EndsWith(
                ".Tests",
                StringComparison.Ordinal))
            .Where(project => !project.Name.StartsWith(
                "Lari.Samples.",
                StringComparison.Ordinal))
            .OrderBy(project => project.Name)
            .ToArray();
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Lari.slnx"))
                && Directory.Exists(Path.Combine(directory.FullName, "Lari")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Could not locate the OSS repository root containing Lari.slnx and Lari/.");
    }

    private static bool IsProductionSource(string path)
        => !path.Contains(
               $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
               StringComparison.Ordinal)
           && !path.Contains(
               $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
               StringComparison.Ordinal)
           && !path.Contains(".Tests", StringComparison.Ordinal)
           && !path.Contains(
               $"{Path.DirectorySeparatorChar}Lari.Samples.",
               StringComparison.Ordinal);

    private static IReadOnlyList<string> FindNamespacePathExceptions(
        string repositoryRoot,
        string projectName,
        IReadOnlySet<string> legacyFolders)
    {
        var projectRoot = Path.Combine(repositoryRoot, "Lari", projectName);
        var exceptions = new List<string>();

        foreach (var path in Directory
                     .EnumerateFiles(projectRoot, "*.cs", SearchOption.AllDirectories)
                     .Where(IsProductionSource))
        {
            var relativePath = Path
                .GetRelativePath(projectRoot, path)
                .Replace(Path.DirectorySeparatorChar, '/');
            var relativeDirectory = Path.GetDirectoryName(relativePath)?
                .Replace(Path.DirectorySeparatorChar, '/')
                ?? string.Empty;
            var expectedNamespace = string.IsNullOrEmpty(relativeDirectory)
                ? projectName
                : $"{projectName}.{relativeDirectory.Replace('/', '.')}";
            var source = File.ReadAllText(path);
            var namespaceMatch = NamespacePattern.Match(source);
            var actualNamespace = namespaceMatch.Success
                ? namespaceMatch.Groups["namespace"].Value
                : "<missing>";
            var firstFolder = relativePath.Contains('/')
                ? relativePath[..relativePath.IndexOf('/')]
                : string.Empty;
            var reasons = new List<string>();

            if (string.IsNullOrEmpty(firstFolder))
            {
                reasons.Add("legacy-root");
            }
            if (legacyFolders.Contains(firstFolder))
            {
                reasons.Add("legacy-bucket");
            }
            if (!actualNamespace.Equals(
                    expectedNamespace,
                    StringComparison.Ordinal))
            {
                reasons.Add("namespace-path-mismatch");
            }

            if (reasons.Count > 0)
            {
                exceptions.Add(
                    $"{projectName}/{relativePath} | {actualNamespace} | {expectedNamespace} | {string.Join(',', reasons)}");
            }
        }

        return exceptions;
    }

    private static IReadOnlyList<string> FindTestNamespacePathViolations(
        string repositoryRoot,
        string projectName)
    {
        var projectRoot = Path.Combine(repositoryRoot, "Lari", projectName);

        return Directory
            .EnumerateFiles(projectRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .Where(path => !path.Contains(
                $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
            .Select(path =>
            {
                var relativeDirectory = Path.GetDirectoryName(
                    Path.GetRelativePath(projectRoot, path));
                var expectedNamespace = string.IsNullOrEmpty(relativeDirectory)
                    ? projectName
                    : $"{projectName}.{relativeDirectory.Replace(
                        Path.DirectorySeparatorChar,
                        '.')}";
                var namespaceMatch = NamespacePattern.Match(File.ReadAllText(path));
                var actualNamespace = namespaceMatch.Success
                    ? namespaceMatch.Groups["namespace"].Value
                    : "<missing>";

                return (Path: path, Actual: actualNamespace, Expected: expectedNamespace);
            })
            .Where(item => !item.Actual.Equals(
                item.Expected,
                StringComparison.Ordinal))
            .Select(item =>
                $"{Path.GetRelativePath(repositoryRoot, item.Path)} | {item.Actual} | {item.Expected}")
            .ToArray();
    }
}

internal sealed record ProjectDescriptor(
    string Name,
    IReadOnlySet<string> ProjectReferences,
    IReadOnlySet<string> PackageReferences)
{
    public static ProjectDescriptor Load(string projectPath)
    {
        var document = XDocument.Load(projectPath);
        var projectReferences = document
            .Descendants()
            .Where(element => element.Name.LocalName == "ProjectReference")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(include => !string.IsNullOrWhiteSpace(include))
            .Select(include => Path.GetFileNameWithoutExtension(
                include!
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar)))
            .ToHashSet(StringComparer.Ordinal);
        var packageReferences = document
            .Descendants()
            .Where(element => element.Name.LocalName == "PackageReference")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(include => !string.IsNullOrWhiteSpace(include))
            .Select(include => include!)
            .ToHashSet(StringComparer.Ordinal);

        return new ProjectDescriptor(
            Path.GetFileNameWithoutExtension(projectPath),
            projectReferences,
            packageReferences);
    }
}

internal static class ProjectDependencyPolicy
{
    private static readonly IReadOnlySet<string> HostingProjects =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "Lari.AI.Api",
            "Lari.AI.Extensions.Web",
            "Lari.AI.Hosting",
            "Lari.AI.Hosting.Status"
        };

    public static IReadOnlyList<string> FindViolations(
        IEnumerable<ProjectDescriptor> projects,
        IReadOnlySet<(string Project, string Dependency)> approvedExceptions)
    {
        var violations = new List<string>();

        foreach (var project in projects)
        {
            if (project.Name == "Lari.AI.Core" && project.ProjectReferences.Count > 0)
            {
                violations.Add(
                    $"Core must not reference LARI projects: {string.Join(", ", project.ProjectReferences)}.");
            }

            if (project.Name == "Lari.AI.Runtime")
            {
                foreach (var dependency in project.ProjectReferences.Where(
                    dependency => dependency != "Lari.AI.Core"))
                {
                    violations.Add(
                        $"Runtime may reference Core only: {project.Name} -> {dependency}.");
                }
            }

            if (!IsAdapter(project.Name))
            {
                continue;
            }

            foreach (var dependency in project.ProjectReferences)
            {
                if (HostingProjects.Contains(dependency))
                {
                    violations.Add(
                        $"Adapters must not reference hosting: {project.Name} -> {dependency}.");
                }

                var dependencyPair = (Project: project.Name, Dependency: dependency);
                if (dependency == "Lari.AI.Runtime"
                    && !approvedExceptions.Contains(dependencyPair))
                {
                    violations.Add(
                        $"Adapter Runtime dependency is not approved: {project.Name} -> {dependency}.");
                }
            }
        }

        return violations;
    }

    public static bool IsAdapter(string projectName)
        => projectName == "Lari.AI.Documents"
           || projectName.StartsWith("Lari.AI.Analytics.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Channels.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Data.Streaming", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Memory.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Observability.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Ocr.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Persistence.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Providers.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Social.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.Storage.", StringComparison.Ordinal)
           || projectName.StartsWith("Lari.AI.VectorStorage.", StringComparison.Ordinal);
}

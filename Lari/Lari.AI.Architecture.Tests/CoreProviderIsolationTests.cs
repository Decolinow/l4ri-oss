using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Lari.AI.Architecture.Tests;

/// <summary>
/// Pins that <c>Lari.AI.Core</c> stays free of provider, channel, persistence and transport SDKs. Core holds contracts
/// only; every vendor dependency lives in an adapter project.
/// </summary>
public sealed class CoreProviderIsolationTests
{
    /// <summary>The only packages Core may reference. Adding one is a deliberate, reviewed change to this list.</summary>
    private static readonly string[] AllowedPackages = ["Microsoft.Extensions.AI.Abstractions"];

    /// <summary>Package name prefixes of provider, channel, storage and transport SDKs that must never reach Core.</summary>
    private static readonly string[] ForbiddenPackagePrefixes =
    [
        "Anthropic", "OpenAI", "Azure.AI", "Google.", "Grpc.", "AWSSDK", "Amazon.", "Mistral", "Cohere", "Ollama",
        "Mongo", "StackExchange.Redis", "Npgsql", "Neo4j", "Confluent.Kafka", "Elastic", "Serilog", "Tesseract",
        "Lari.AI.Providers", "Lari.AI.Channels", "Lari.AI.Social", "Lari.AI.Persistence", "Lari.AI.Storage", "Lari.AI.Distribution",
        "Lari.AI.Runtime", "Lari.AI.Analytics"
    ];

    private static readonly Regex UsingPattern = new(
        @"^\s*(?:global\s+)?using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*)?(?<ns>[A-Za-z_][A-Za-z0-9_.]*)\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    public void Core_ReferencesOnlyAllowlistedPackages()
    {
        var packages = PackageReferences(CoreProject());

        Assert.Equal(
            AllowedPackages.OrderBy(name => name, StringComparer.Ordinal),
            packages.OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public void Core_ReferencesNoProviderOrChannelPackage()
    {
        var violations = FindForbiddenPackages(PackageReferences(CoreProject()));

        Assert.Empty(violations);
    }

    [Fact]
    public void Core_ReferencesNoProject()
    {
        var references = CoreProject().Descendants("ProjectReference").ToArray();

        Assert.Empty(references);
    }

    [Fact]
    public void Core_NoPackageReferencedByAnAdapterWithAVendorSdkLeaksIntoCore()
    {
        // Every non-Microsoft package used by any other production project is a vendor dependency by definition.
        var corePackages = PackageReferences(CoreProject());
        var vendorPackages = LoadOtherProductionProjects()
            .SelectMany(PackageReferences)
            .Where(name => !name.StartsWith("Microsoft.", StringComparison.Ordinal)
                           && !name.StartsWith("System.", StringComparison.Ordinal)
                           && !name.StartsWith("Lari.AI.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        var leaked = corePackages.Where(name => vendorPackages.Contains(name)).ToArray();

        Assert.Empty(leaked);
    }

    [Fact]
    public void Core_SourceUsesOnlyPlatformAndCoreNamespaces()
    {
        var coreRoot = Path.Combine(FindRepositoryRoot(), "Lari", "Lari.AI.Core");
        var violations = Directory
            .EnumerateFiles(coreRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .SelectMany(path => UsingPattern
                .Matches(File.ReadAllText(path))
                .Select(match => (Path: path, Namespace: match.Groups["ns"].Value)))
            .Where(entry => !IsAllowedNamespace(entry.Namespace))
            .Select(entry => $"{Path.GetRelativePath(coreRoot, entry.Path)}: using {entry.Namespace}")
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void Detector_FlagsProviderSdkPackages()
    {
        var violations = FindForbiddenPackages(
        [
            "Microsoft.Extensions.AI.Abstractions", "Anthropic.SDK", "OpenAI", "Google.Cloud.AIPlatform.V1",
            "AWSSDK.BedrockRuntime", "MongoDB.Driver", "Lari.AI.Providers.Fal"
        ]);

        Assert.Equal(
            ["Anthropic.SDK", "OpenAI", "Google.Cloud.AIPlatform.V1", "AWSSDK.BedrockRuntime", "MongoDB.Driver", "Lari.AI.Providers.Fal"],
            violations);
    }

    [Fact]
    public void Detector_RejectsProviderNamespacesInSource()
    {
        Assert.False(IsAllowedNamespace("Anthropic.SDK"));
        Assert.False(IsAllowedNamespace("Lari.AI.Providers.Fal"));
        Assert.True(IsAllowedNamespace("Microsoft.Extensions.AI"));
        Assert.True(IsAllowedNamespace("Lari.AI.Core.Generation.Domain"));
        Assert.True(IsAllowedNamespace("System.Text.Json"));
    }

    /// <summary>True when a package or project id is a provider, channel, social or other family package Core must not use.</summary>
    internal static bool IsForbiddenInCore(string packageId)
        => FindForbiddenPackages([packageId]).Length > 0;

    private static string[] FindForbiddenPackages(IEnumerable<string> packages)
        => packages
            .Where(name => ForbiddenPackagePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

    private static bool IsAllowedNamespace(string ns)
        => ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)
           || ns == "Microsoft.Extensions.AI" || ns.StartsWith("Microsoft.Extensions.AI.", StringComparison.Ordinal)
           || ns == "Lari.AI.Core" || ns.StartsWith("Lari.AI.Core.", StringComparison.Ordinal);

    private static XDocument CoreProject()
        => XDocument.Load(Path.Combine(FindRepositoryRoot(), "Lari", "Lari.AI.Core", "Lari.AI.Core.csproj"));

    private static string[] PackageReferences(XDocument project)
        => project
            .Descendants("PackageReference")
            .Select(element => (string?)element.Attribute("Include") ?? (string?)element.Attribute("Update") ?? string.Empty)
            .Where(name => name.Length > 0)
            .ToArray();

    private static IEnumerable<XDocument> LoadOtherProductionProjects()
        => Directory
            .EnumerateFiles(Path.Combine(FindRepositoryRoot(), "Lari"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .Where(path =>
            {
                var name = Path.GetFileNameWithoutExtension(path);
                return name != "Lari.AI.Core" && !name.EndsWith(".Tests", StringComparison.Ordinal)
                       && !name.StartsWith("Lari.Samples.", StringComparison.Ordinal)
                       && name != "Lari.AI.Testing.Http" && name != "Lari.AI.Benchmarks";
            })
            .Select(path => XDocument.Load(path));

    private static bool IsBuildOutput(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
           || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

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
}

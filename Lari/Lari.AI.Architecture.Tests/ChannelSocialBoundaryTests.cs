using System.Text.RegularExpressions;
using Xunit;

namespace Lari.AI.Architecture.Tests;

/// <summary>
/// Pins the boundary between the Channels family (messaging) and the Social family (publishing). The rules live in
/// <see cref="ChannelSocialBoundaryPolicy"/> so each one has a negative self-test on a synthetic input; the tests on
/// the real tree only feed it the repository.
/// </summary>
public sealed class ChannelSocialBoundaryTests
{
    [Fact]
    public void SocialContracts_FollowTheContractPolicy()
    {
        Assert.Empty(ChannelSocialBoundaryPolicy.FindSocialContractViolations(LoadProductionProjects()));
    }

    [Fact]
    public void SocialContractRule_RejectsContractAdapterAndRuntimeViolations()
    {
        ProjectDescriptor[] invalid =
        [
            Project("Lari.AI.Social", ["Lari.AI.Core", "Lari.AI.Channels"]),
            Project("Lari.AI.Social.Meta", ["Lari.AI.Core", "Lari.AI.Social", "Lari.AI.Runtime"]),
            Project("Lari.AI.Runtime", ["Lari.AI.Core", "Lari.AI.Social"])
        ];

        var violations = ChannelSocialBoundaryPolicy.FindSocialContractViolations(invalid);

        Assert.Contains(violations, v => v.StartsWith("Lari.AI.Social references", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Lari.AI.Social.Meta references", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("Lari.AI.Runtime references", StringComparison.Ordinal));
    }

    [Fact]
    public void Channels_AndSocial_DoNotReferenceEachOther()
    {
        Assert.Empty(ChannelSocialBoundaryPolicy.FindCrossFamilyReferences(LoadProductionProjects()));
    }

    [Fact]
    public void CrossFamilyReferenceRule_RejectsProjectAndPackageReferencesInBothDirections()
    {
        ProjectDescriptor[] invalid =
        [
            new("Lari.AI.Channels.Email", new HashSet<string> { "Lari.AI.Core" }, new HashSet<string> { "Lari.AI.Social" }),
            new("Lari.AI.Channels.WhatsApp", new HashSet<string> { "Lari.AI.Social.Meta" }, new HashSet<string>()),
            new("Lari.AI.Social.X", new HashSet<string> { "Lari.AI.Channels" }, new HashSet<string>()),
            new("Lari.AI.Social.Meta", new HashSet<string>(), new HashSet<string> { "Lari.AI.Channels.Email" }),
            new("Lari.AI.Social.TikTok", new HashSet<string> { "Lari.AI.Social", "Lari.AI.Core" }, new HashSet<string>())
        ];

        var violations = ChannelSocialBoundaryPolicy.FindCrossFamilyReferences(invalid);

        Assert.Equal(4, violations.Count);
        Assert.DoesNotContain(violations, v => v.Contains("Lari.AI.Social.TikTok", StringComparison.Ordinal));
    }

    [Fact]
    public void Channels_AndSocial_DoNotUseEachOthersNamespaces()
    {
        Assert.Empty(ChannelSocialBoundaryPolicy.FindCrossFamilyNamespaceUses(LoadFamilySources()));
    }

    [Fact]
    public void CrossFamilyNamespaceRule_RejectsUsingsAndWrittenOutNamespaces()
    {
        var violations = ChannelSocialBoundaryPolicy.FindCrossFamilyNamespaceUses(
        [
            new("Lari.AI.Social.Meta", "Application/A.cs", "using Lari.AI.Channels.Domain;\nclass A {}"),
            new("Lari.AI.Channels.Email", "Application/B.cs", "class B { Lari.AI.Social.Domain.PublishResult R; }"),
            new("Lari.AI.Channels.Grpc", "C.cs", "// Lari.AI.Social is only named in a comment\nusing Lari.AI.Channels.Domain;"),
            new("Lari.AI.Social.X", "D.cs", "using Lari.AI.Social.Domain;")
        ]);

        Assert.Equal(2, violations.Count);
    }

    [Fact]
    public void CoreOwnsTheSharedHelpers()
    {
        Assert.Empty(ChannelSocialBoundaryPolicy.FindSharedHelperViolations(LoadFamilySources()));

        var coreTypes = ChannelSocialBoundaryPolicy.DeclaredTypes(LoadSources("Lari.AI.Core"));
        Assert.Contains(coreTypes, type => type.Name == "StableIdempotencyKey");
        Assert.Contains(coreTypes, type => type.Name == "OutboundHttp");
    }

    [Fact]
    public void SharedHelperRule_RejectsDuplicatesInEitherFamily()
    {
        var violations = ChannelSocialBoundaryPolicy.FindSharedHelperViolations(
        [
            new("Lari.AI.Channels.Email", "Domain/StableIdempotencyKey.cs", "internal static class StableIdempotencyKey {}"),
            new("Lari.AI.Social.X", "Application/OutboundHttp.cs", "public sealed class OutboundHttp {}"),
            new("Lari.AI.Social.Meta", "Application/OutboundHttpResponse.cs", "public sealed record OutboundHttpResponse(int Status);"),
            new("Lari.AI.Social.TikTok", "Application/Ok.cs", "public sealed class TikTokClient {}")
        ]);

        Assert.Equal(3, violations.Count);
    }

    [Fact]
    public void SocialNaming_UsesNoChannelVocabulary()
    {
        Assert.Empty(ChannelSocialBoundaryPolicy.FindNamingViolations(LoadFamilySources()));
    }

    [Fact]
    public void NamingRule_RejectsChannelTypeNamesAndTheWrongModuleCategory()
    {
        var violations = ChannelSocialBoundaryPolicy.FindNamingViolations(
        [
            new("Lari.AI.Social.X", "A.cs", "public sealed class ChannelHttpHelper {}"),
            new("Lari.AI.Social.X", "B.cs", "internal sealed class ChannelInternal {}\nvar c = ModuleCategory.Channels;"),
            new("Lari.AI.Channels.Email", "C.cs", "var c = ModuleCategory.Social;"),
            new("Lari.AI.Social.Meta", "D.cs", "public sealed class SocialAccountReference { const string V = \"channelAccountId\"; }"),
            new("Lari.AI.Channels.Email", "E.cs", "public sealed class ChannelConversation {}\nvar c = ModuleCategory.Channels;")
        ]);

        // A: public type with Channel in its name. B: wrong category (the internal type is not public). C: wrong category.
        Assert.Equal(3, violations.Count);
    }

    [Fact]
    public void AccountKeys_AreReadOnlyThroughThePlatformMetadataReader()
    {
        var sources = LoadFamilySources().Where(source => !source.Project.Contains(".Tests", StringComparison.Ordinal));

        Assert.Empty(ChannelSocialBoundaryPolicy.FindDirectAccountKeyReads(sources));
    }

    [Fact]
    public void AccountKeyRule_RejectsDirectReadsAndLiteralsOutsideTheReader()
    {
        var violations = ChannelSocialBoundaryPolicy.FindDirectAccountKeyReads(
        [
            new("Lari.AI.Social", "Domain/PlatformMetadataKeys.cs", "public const string AccountId = \"socialAccountId\"; public const string LegacyAccountId = \"channelAccountId\";"),
            new("Lari.AI.Social", "Application/PlatformMetadataReader.cs", "GetString(m, PlatformMetadataKeys.AccountId) ?? GetString(m, PlatformMetadataKeys.LegacyAccountId);"),
            new("Lari.AI.Social.X", "A.cs", "metadata.TryGetValue(PlatformMetadataKeys.AccountId, out var v);"),
            new("Lari.AI.Social.TikTok", "B.cs", "metadata.ContainsKey(\"channelAccountId\");"),
            new("Lari.AI.Social.Meta", "C.cs", "PlatformMetadataReader.GetAccountId(metadata);")
        ]);

        Assert.Equal(2, violations.Count);
    }

    [Fact]
    public void Social_IsAdapterAndForbiddenInCore()
    {
        Assert.True(ProjectDependencyPolicy.IsAdapter("Lari.AI.Social.Meta"));
        Assert.False(ProjectDependencyPolicy.IsAdapter("Lari.AI.Social"));
        Assert.True(CoreProviderIsolationTests.IsForbiddenInCore("Lari.AI.Social"));
        Assert.True(CoreProviderIsolationTests.IsForbiddenInCore("Lari.AI.Social.Meta"));
    }

    private static ProjectDescriptor Project(string name, string[] projectReferences)
        => new(name, new HashSet<string>(projectReferences), new HashSet<string>());

    private static IReadOnlyList<ProjectDescriptor> LoadProductionProjects()
    {
        var lariRoot = Path.Combine(FindRepositoryRoot(), "Lari");
        return Directory
            .EnumerateFiles(lariRoot, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .Select(ProjectDescriptor.Load)
            .Where(project => !project.Name.EndsWith(".Tests", StringComparison.Ordinal))
            .Where(project => !project.Name.StartsWith("Lari.Samples.", StringComparison.Ordinal))
            .OrderBy(project => project.Name, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Sources of every Channels and Social project, tests included, for the source rules.</summary>
    private static IReadOnlyList<SourceFile> LoadFamilySources()
    {
        var lariRoot = Path.Combine(FindRepositoryRoot(), "Lari");
        return Directory
            .EnumerateDirectories(lariRoot, "Lari.AI.*")
            .Select(path => Path.GetFileName(path)!)
            .Where(name => ChannelSocialBoundaryPolicy.InFamily(name, "Lari.AI.Channels")
                           || ChannelSocialBoundaryPolicy.InFamily(name, "Lari.AI.Social"))
            .SelectMany(LoadSources)
            .ToArray();
    }

    private static IReadOnlyList<SourceFile> LoadSources(string projectName)
    {
        var projectRoot = Path.Combine(FindRepositoryRoot(), "Lari", projectName);
        return Directory
            .EnumerateFiles(projectRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .Select(path => new SourceFile(
                projectName,
                Path.GetRelativePath(projectRoot, path).Replace(Path.DirectorySeparatorChar, '/'),
                File.ReadAllText(path)))
            .ToArray();
    }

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

internal sealed record SourceFile(string Project, string Path, string Text);

internal sealed record DeclaredType(string Project, string Path, string Name, bool IsPublic);

/// <summary>The Channels and Social boundary rules, as pure functions over projects and sources.</summary>
internal static class ChannelSocialBoundaryPolicy
{
    private const string Channels = "Lari.AI.Channels";
    private const string Social = "Lari.AI.Social";

    /// <summary>Type names that only <c>Lari.AI.Core</c> may declare (the shared helpers).</summary>
    private static readonly Regex SharedHelperName = new(
        @"^(StableIdempotencyKey|OutboundHttp\w*|ChannelHttp\w*)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex TypeDeclaration = new(
        @"^[ \t]*(?<mods>(?:(?:public|internal|private|protected|sealed|static|abstract|partial|readonly|file|unsafe|new)[ \t]+)*)(?:class|record(?:[ \t]+(?:struct|class))?|struct|interface|enum)[ \t]+(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static bool InFamily(string name, string family)
        => name == family || name.StartsWith(family + ".", StringComparison.Ordinal);

    public static IReadOnlyList<string> FindSocialContractViolations(IEnumerable<ProjectDescriptor> projects)
    {
        var all = projects.ToArray();
        var violations = all
            .Where(project => InFamily(project.Name, Social))
            .Where(project =>
            {
                var allowed = project.Name == Social
                    ? new HashSet<string> { "Lari.AI.Core" }
                    : new HashSet<string> { "Lari.AI.Core", Social, "Lari.AI.Storage" };
                return project.ProjectReferences.Except(allowed).Any();
            })
            .Select(project => $"{project.Name} references: {string.Join(", ", project.ProjectReferences)}")
            .ToList();

        violations.AddRange(all
            .Where(project => project.Name == "Lari.AI.Runtime")
            .Where(project => project.ProjectReferences.Any(reference => reference.StartsWith(Social, StringComparison.Ordinal)))
            .Select(project => $"{project.Name} references a Social project"));
        return violations;
    }

    public static IReadOnlyList<string> FindCrossFamilyReferences(IEnumerable<ProjectDescriptor> projects)
    {
        var violations = new List<string>();
        foreach (var project in projects)
        {
            var forbidden = ForbiddenFamily(project.Name);
            if (forbidden is null)
            {
                continue;
            }

            foreach (var reference in project.ProjectReferences.Concat(project.PackageReferences)
                         .Where(reference => InFamily(reference, forbidden)))
            {
                violations.Add($"{project.Name} references {reference}");
            }
        }

        return violations;
    }

    public static IReadOnlyList<string> FindCrossFamilyNamespaceUses(IEnumerable<SourceFile> sources)
    {
        var violations = new List<string>();
        foreach (var source in sources)
        {
            var forbidden = ForbiddenFamily(source.Project);
            if (forbidden is null)
            {
                continue;
            }

            var pattern = new Regex($@"\b{Regex.Escape(forbidden)}\b", RegexOptions.CultureInvariant);
            foreach (var line in CodeLines(source.Text).Where(line => pattern.IsMatch(line)))
            {
                violations.Add($"{source.Project}/{source.Path}: {line.Trim()}");
            }
        }

        return violations;
    }

    public static IReadOnlyList<DeclaredType> DeclaredTypes(IEnumerable<SourceFile> sources)
        => sources
            .SelectMany(source => TypeDeclaration.Matches(source.Text).Select(match => new DeclaredType(
                source.Project,
                source.Path,
                match.Groups["name"].Value,
                Regex.IsMatch(match.Groups["mods"].Value, @"\bpublic\b"))))
            .ToArray();

    public static IReadOnlyList<string> FindSharedHelperViolations(IEnumerable<SourceFile> sources)
        => DeclaredTypes(sources.Where(source => source.Project != "Lari.AI.Core"))
            .Where(type => SharedHelperName.IsMatch(type.Name))
            .Select(type => $"{type.Project}/{type.Path} declares {type.Name}")
            .ToArray();

    public static IReadOnlyList<string> FindNamingViolations(IEnumerable<SourceFile> sources)
    {
        var violations = new List<string>();
        foreach (var source in sources)
        {
            var isSocialProduction = InFamily(source.Project, Social)
                                     && !source.Project.EndsWith(".Tests", StringComparison.Ordinal)
                                     && !source.Project.Contains(".Tests.", StringComparison.Ordinal);
            if (isSocialProduction)
            {
                violations.AddRange(DeclaredTypes([source])
                    .Where(type => type.IsPublic && type.Name.Contains("Channel", StringComparison.Ordinal))
                    .Select(type => $"{source.Project}/{source.Path}: public type {type.Name} has Channel in its name"));
            }

            if (InFamily(source.Project, Social) && source.Text.Contains("ModuleCategory.Channels", StringComparison.Ordinal))
            {
                violations.Add($"{source.Project}/{source.Path}: a Social project declares ModuleCategory.Channels");
            }

            if (InFamily(source.Project, Channels) && source.Text.Contains("ModuleCategory.Social", StringComparison.Ordinal))
            {
                violations.Add($"{source.Project}/{source.Path}: a Channels project declares ModuleCategory.Social");
            }
        }

        return violations;
    }

    /// <summary>
    /// Only <c>PlatformMetadataKeys</c> may hold the account key literals and only <c>PlatformMetadataReader</c> may
    /// read them; every other reader goes through <c>GetAccountId</c> / <c>HasAccountKey</c>, so the legacy alias is
    /// never silently dropped by a direct dictionary lookup.
    /// </summary>
    public static IReadOnlyList<string> FindDirectAccountKeyReads(IEnumerable<SourceFile> sources)
    {
        var pattern = new Regex(
            @"PlatformMetadataKeys\s*\.\s*(?:AccountId|LegacyAccountId)\b|""channelAccountId""|""socialAccountId""",
            RegexOptions.CultureInvariant);
        var allowed = new[] { "Domain/PlatformMetadataKeys.cs", "Application/PlatformMetadataReader.cs" };

        return sources
            .Where(source => InFamily(source.Project, Social))
            .Where(source => !(source.Project == Social && allowed.Contains(source.Path, StringComparer.Ordinal)))
            .SelectMany(source => CodeLines(source.Text)
                .Where(line => pattern.IsMatch(line))
                .Select(line => $"{source.Project}/{source.Path}: {line.Trim()}"))
            .ToArray();
    }

    private static string? ForbiddenFamily(string projectName)
        => InFamily(projectName, Channels) ? Social
            : InFamily(projectName, Social) ? Channels
            : null;

    private static IEnumerable<string> CodeLines(string text)
        => text
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal));
}

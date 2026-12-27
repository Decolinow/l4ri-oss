using System.Text.RegularExpressions;
using Xunit;

namespace Lari.AI.Architecture.Tests;

/// <summary>
/// test code must never carry a built-in endpoint for local infrastructure. A developer
/// machine may host a real cluster on the default ports, so external infrastructure is used only
/// when its <c>LARI_TEST_*</c> variable is set explicitly. A source line may opt out with an
/// <c>infra-guard: allow</c> comment when it names a container-internal port.
/// </summary>
public sealed class TestInfrastructureEndpointGuardTests
{
    private const string AllowMarker = "infra-guard: allow";

    private static readonly Regex LoopbackWithInfrastructurePort = new(
        @"(?i)(127\.0\.0\.1|localhost|\[::1\]|0\.0\.0\.0)\s*(:|;\s*port\s*=|,)\s*" +
        @"(6379|27017|6333|6334|5432|7687|9092|9200|9300|9000|4443|3100|3200|4317|4318|10000|10001|10002)\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex DevelopmentStorageShortcut = new(
        @"UseDevelopmentStorage\s*=",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ExternalEndpointDefaultName = new(
        @"\b(Default(Mongo|Redis|Postgres|Qdrant|Neo4j|S3|Gcs|AzureBlob)\w*|" +
        @"(Mongo|Redis|Postgres|Qdrant|Neo4j|S3|Gcs|AzureBlob)\w*(Endpoint|Uri|Host|Port|Connection\w*|Url)Default)\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    [Fact]
    public void TestSources_ContainNoBuiltInLocalInfrastructureEndpoint()
    {
        var repositoryRoot = FindRepositoryRoot();
        var violations = new List<string>();

        foreach (var path in EnumerateTestSources(repositoryRoot))
        {
            var isInfrastructureFile = Path.GetFileName(path)
                .Contains("Infrastructure", StringComparison.OrdinalIgnoreCase);
            var lineNumber = 0;
            foreach (var line in File.ReadLines(path))
            {
                lineNumber++;
                var finding = FindViolation(line, isInfrastructureFile);
                if (finding is not null)
                {
                    violations.Add($"{Path.GetRelativePath(repositoryRoot, path)}:{lineNumber}: {finding}");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Test infrastructure must not default to local endpoints; read them from an explicit LARI_TEST_* "
            + "variable and skip when it is unset:" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Scanner_FlagsKnownOffendingLines_AndAcceptsSafeOnes()
    {
        // Built from parts so this file does not itself contain an offending literal.
        var loopback = "127.0.0" + ".1";
        Assert.NotNull(FindViolation($"var c = \"{loopback}:6379\";", isInfrastructureFile: false));
        Assert.NotNull(FindViolation($"\"Host={loopback};Port=5432;Database=x\"", isInfrastructureFile: false));
        Assert.NotNull(FindViolation("\"local" + "host:27017\"", isInfrastructureFile: false));
        Assert.NotNull(FindViolation("\"UseDevelopment" + "Storage=true\"", isInfrastructureFile: false));
        Assert.NotNull(FindViolation("public const string Def" + "aultRedisConnection = \"x\";", isInfrastructureFile: true));
        Assert.Null(FindViolation($"\"http://{loopback}:1\"", isInfrastructureFile: false));
        Assert.Null(FindViolation("\"redis.invalid:6379\"", isInfrastructureFile: false));
        Assert.Null(FindViolation($"\"{loopback}:6379\" // {AllowMarker}", isInfrastructureFile: false));
    }

    /// <summary>
    /// The <c>auto</c> mode skips infrastructure tests when Docker is missing, which suits a developer machine; a
    /// workflow that runs tests must require the containers, or a runner without Docker would pass.
    /// </summary>
    [Fact]
    public void Workflows_ThatRunTests_RequireDisposableContainers()
    {
        var workflows = Directory
            .EnumerateFiles(Path.Combine(FindRepositoryRoot(), ".github", "workflows"), "*.yml")
            .Select(path => (Name: Path.GetFileName(path), Text: File.ReadAllText(path)))
            .Where(workflow => workflow.Text.Contains("dotnet test", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(workflows);
        Assert.All(workflows, workflow =>
        {
            var modes = Regex.Matches(workflow.Text, @"LARI_TEST_INFRA_MODE\s*[:=]\s*(\S+)")
                .Select(match => match.Groups[1].Value)
                .ToArray();
            Assert.True(
                modes.Length > 0 && modes.All(mode => mode == "testcontainers"),
                $"{workflow.Name} runs tests and must set LARI_TEST_INFRA_MODE to testcontainers.");
        });
    }

    private static string? FindViolation(string line, bool isInfrastructureFile)
    {
        if (line.Contains(AllowMarker, StringComparison.Ordinal))
        {
            return null;
        }

        if (LoopbackWithInfrastructurePort.IsMatch(line))
        {
            return "loopback host with a well-known infrastructure port: " + line.Trim();
        }

        if (DevelopmentStorageShortcut.IsMatch(line))
        {
            return "emulator shortcut connection string: " + line.Trim();
        }

        if (isInfrastructureFile && ExternalEndpointDefaultName.IsMatch(line))
        {
            return "built-in default for an external endpoint: " + line.Trim();
        }

        return null;
    }

    private static IEnumerable<string> EnumerateTestSources(string repositoryRoot)
    {
        var projectsRoot = Path.Combine(repositoryRoot, "Lari");
        foreach (var directory in Directory.EnumerateDirectories(projectsRoot))
        {
            var name = Path.GetFileName(directory);
            var isTestCode = name.EndsWith(".Tests", StringComparison.Ordinal)
                             || name.EndsWith(".ContractTests", StringComparison.Ordinal)
                             || name.Equals("Lari.AI.Testing.Http", StringComparison.Ordinal)
                             || name.Equals("Lari.AI.Persistence.Integration.ProcessHost", StringComparison.Ordinal);
            if (!isTestCode)
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
            {
                var segments = path.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries);
                if (segments.Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                                            || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                yield return path;
            }
        }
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

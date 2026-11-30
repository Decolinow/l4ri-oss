using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>The deterministic entity filter: the junk seen in a real graph is rejected, real names survive.</summary>
public sealed class EntityQualityFilterTests
{
    [Theory]
    // file names and paths
    [InlineData("index.md")]
    [InlineData("README.md")]
    [InlineData("Lari.AI.Core.csproj")]
    [InlineData("appsettings.json")]
    [InlineData(".docx")]
    [InlineData("scripts/real-tests/lib/client.mjs")]
    [InlineData("/api/admin/settings")]
    [InlineData("C:\\repos\\lari\\compose.yaml")]
    // URLs
    [InlineData("http://localhost:8080/health/ready")]
    [InlineData("www.example.com")]
    // namespaces and dotted identifiers
    [InlineData("Lari.AI.Runtime")]
    [InlineData("Lari.AI.Core")]
    [InlineData("ClaimTypes.NameIdentifier")]
    [InlineData("lari.agent.runs")]
    // code identifiers
    [InlineData("IMemoryService")]
    [InlineData("RagIngestionRunner")]
    [InlineData("EntityExtractionFailedException")]
    [InlineData("ChatModelEntityExtractor")]
    [InlineData("ApproveToolAsync")]
    [InlineData("agentId")]
    [InlineData("blockingReason")]
    [InlineData("TryAddSingleton()")]
    [InlineData("search_memory")]
    [InlineData("LARI_ENCRYPTION_KEY")]
    // configuration keys
    [InlineData("Rag:EntityExtraction:Enabled")]
    [InlineData("Rag__EntityExtraction__Enabled")]
    [InlineData("storage-local")]
    [InlineData("--no-build")]
    // numbers and versions
    [InlineData("10")]
    [InlineData("3.12.1")]
    [InlineData("v2.0")]
    // length
    [InlineData("A")]
    [InlineData("C#")]
    [InlineData("This is a very long phrase that is clearly a sentence and not an entity name at all")]
    // generic words and common acronyms
    [InlineData("Administrator")]
    [InlineData("Core")]
    [InlineData("Runtime")]
    [InlineData("HTTP")]
    [InlineData("HTTPS")]
    [InlineData("JSON")]
    [InlineData("API")]
    [InlineData("tenant")]
    public void RejectsJunk(string name)
    {
        Assert.NotNull(EntityQualityFilter.RejectReason(name));
        Assert.False(EntityQualityFilter.IsAcceptable(name));
    }

    [Theory]
    [InlineData(".js", "file")]
    [InlineData(".JS", "file")]
    [InlineData("..js", "file")]
    [InlineData("", "empty")]
    [InlineData(" ", "empty")]
    [InlineData("a", "short")]
    [InlineData(".", null)]
    [InlineData("x.", null)]
    [InlineData("\U0001D49CFoo.js", null)]
    [InlineData("\U0001D49C", "number")]
    [InlineData("\U0001D4B6\U0001D4B7.js", null)]
    public void NeverThrowsOnShortOrMalformedNames(string name, string? expected)
    {
        var reason = EntityQualityFilter.RejectReason(name, "technology");
        if (expected is not null)
        {
            Assert.Equal(expected, reason);
        }
    }

    [Theory]
    [InlineData("MongoDB", "product")]
    [InlineData("Neo4j", "product")]
    [InlineData("Qdrant", "product")]
    [InlineData("Anthropic", "organization")]
    [InlineData("OpenRouter", "organization")]
    [InlineData("OpenAI", "organization")]
    [InlineData("Helm", "technology")]
    [InlineData("Kubernetes", "technology")]
    [InlineData("Redis", "technology")]
    [InlineData("PostgreSQL", "technology")]
    [InlineData("OpenTelemetry", "technology")]
    [InlineData("OAuth", "technology")]
    [InlineData("gRPC", "technology")]
    [InlineData("SignalR", "technology")]
    [InlineData("GitHub", "organization")]
    [InlineData("Node.js", "technology")]
    [InlineData("ASP.NET", "technology")]
    [InlineData("Vue.js", "technology")]
    [InlineData("Docker Compose", "technology")]
    [InlineData("Vertex AI", "product")]
    [InlineData("iPhone", "product")]
    [InlineData("S3", "product")]
    [InlineData("Z.AI", "organization")]
    [InlineData("Seattle", "location")]
    [InlineData("Ada Lovelace", "person")]
    [InlineData("tesseract", "technology")]
    public void KeepsRealNames(string name, string type)
    {
        Assert.Null(EntityQualityFilter.RejectReason(name, type));
    }

    [Theory]
    [InlineData("TenantId")]
    [InlineData("BudgetExceeded")]
    [InlineData("DefaultAgent")]
    public void TwoPartCodeWordTokensAreRejectedUnlessTheModelCalledThemANamedThing(string name)
    {
        Assert.NotNull(EntityQualityFilter.RejectReason(name, "technology"));
        Assert.Null(EntityQualityFilter.RejectReason(name, "product"));
    }

    [Theory]
    [InlineData("hooks")]
    [InlineData("lease")]
    public void LowercaseCommonWordsTypedAsTechnologyAreRejected(string name)
    {
        Assert.Equal("generic", EntityQualityFilter.RejectReason(name, "technology"));
    }

    [Theory]
    [InlineData("k8s")]
    [InlineData("s3")]
    [InlineData("i18n")]
    public void ALowercaseTokenThatMixesLettersAndDigitsIsAName(string name)
    {
        Assert.Null(EntityQualityFilter.RejectReason(name, "technology"));
    }

    [Theory]
    [InlineData("organisation", "organization")]
    [InlineData("Company", "organization")]
    [InlineData("city", "location")]
    [InlineData("framework", "technology")]
    [InlineData("service", "product")]
    [InlineData("topic", "concept")]
    [InlineData("something odd", "other")]
    [InlineData("", "other")]
    [InlineData(null, "other")]
    public void NormalizeTypeMapsOntoTheSmallVocabulary(string? type, string expected)
    {
        Assert.Equal(expected, EntityQualityFilter.NormalizeType(type));
        Assert.Contains(expected, EntityQualityFilter.Types);
    }

    [Fact]
    public void NamedTypesAreThePersonOrganizationProductAndLocation()
    {
        Assert.True(EntityQualityFilter.IsNamedType("person"));
        Assert.True(EntityQualityFilter.IsNamedType("organization"));
        Assert.True(EntityQualityFilter.IsNamedType("product"));
        Assert.True(EntityQualityFilter.IsNamedType("location"));
        Assert.False(EntityQualityFilter.IsNamedType("technology"));
        Assert.False(EntityQualityFilter.IsNamedType("concept"));
    }
}

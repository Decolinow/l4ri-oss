using Lari.AI.Core.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Retrieval.Domain;

public class RagImportSettingsTests
{
    [Fact]
    public void CreateDefault_AppliesDocumentedLimitsAndExtensions()
    {
        var settings = RagImportSettings.CreateDefault("tenant-1");

        Assert.Equal("tenant-1", settings.TenantId);
        Assert.Equal(10, settings.MaxUploadBatchSize);
        Assert.Equal(25, settings.MaxFileSizeMb);
        Assert.Contains(".txt", settings.AllowedExtensions);
        Assert.Contains(".md", settings.AllowedExtensions);
        Assert.Contains(".pdf", settings.AllowedExtensions);
        Assert.Contains(".docx", settings.AllowedExtensions);
        Assert.Contains(".xlsx", settings.AllowedExtensions);
    }

    [Fact]
    public void With_OverridesOnlyRequestedMembers()
    {
        var settings = RagImportSettings.CreateDefault("tenant-1") with
        {
            MaxUploadBatchSize = 50,
            MaxFileSizeMb = 5,
            AllowedExtensions = [".txt", ".md"]
        };

        Assert.Equal(50, settings.MaxUploadBatchSize);
        Assert.Equal(5, settings.MaxFileSizeMb);
        Assert.Equal([".txt", ".md"], settings.AllowedExtensions);
    }
}

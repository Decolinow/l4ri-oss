using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiRagUnknownCollectionJourneyTests
{
    [Fact]
    public async Task UnknownCollection_AnswersNotFoundOnEveryRagRoute()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var enable = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector", new { isEnabled = true }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        var missing = Guid.NewGuid();
        var root = $"/api/admin/rag/collections/{missing}";

        using var text = await tenant.Client.PostAsJsonAsync(
            $"{root}/documents",
            new
            {
                title = "Doc",
                description = "d",
                tags = Array.Empty<string>(),
                importance = 3,
                fileName = "doc.md",
                contentType = "text/markdown",
                content = "some content"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, text.StatusCode);

        using var search = await tenant.Client.PostAsJsonAsync(
            $"{root}/search",
            new { query = "anything", limit = 3 },
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, search.StatusCode);

        using var upload = new MultipartFormDataContent
        {
            { new ByteArrayContent("Some uploaded text."u8.ToArray()), "file", "a.txt" },
            { new StringContent("Upload"), "title" }
        };
        using var uploadResponse = await tenant.Client.PostAsync($"{root}/documents/upload", upload, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, uploadResponse.StatusCode);

        using var preview = new MultipartFormDataContent
        {
            { new ByteArrayContent("Some previewed text."u8.ToArray()), "file", "a.txt" }
        };
        using var previewResponse = await tenant.Client.PostAsync($"{root}/documents/preview", preview, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, previewResponse.StatusCode);

        using var import = new MultipartFormDataContent
        {
            { new ByteArrayContent("Some imported text."u8.ToArray()), "files", "a.txt" }
        };
        using var importResponse = await tenant.Client.PostAsync($"{root}/import", import, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, importResponse.StatusCode);
    }
}

using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.UserMedia.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.UserMedia;

public sealed class VisionOcrFallbackServiceTests
{
    [Fact]
    public async Task ReadsTheTextUnderTheTenantsUsageScope()
    {
        var analysis = new FakeAnalysis(new ImageAnalysisResult(ImageAnalysisStatus.Ok, Json: """{"text":" Total 10 "}"""));

        var text = await new VisionOcrFallbackService(analysis).ReadAsync("tenant-a", new byte[] { 1 }, "image/png", TestContext.Current.CancellationToken);

        Assert.Equal("Total 10", text);
        Assert.Equal("tenant-a", analysis.ScopeTenant);
    }

    [Fact]
    public async Task ABlockedBudgetOrAnUnsupportedImageReadsNothing()
    {
        var analysis = new FakeAnalysis(new ImageAnalysisResult(ImageAnalysisStatus.BudgetBlocked));
        var service = new VisionOcrFallbackService(analysis);

        Assert.Null(await service.ReadAsync("tenant-a", new byte[] { 1 }, "image/png", TestContext.Current.CancellationToken));
        Assert.Null(await service.ReadAsync("tenant-a", new byte[] { 1 }, "image/jp2", TestContext.Current.CancellationToken));
        Assert.Equal(1, analysis.Calls);
    }

    [Fact]
    public async Task WithNoRunItAsksTheHostsClientAndModel()
    {
        var analysis = new FakeAnalysis(new ImageAnalysisResult(ImageAnalysisStatus.ProviderUnavailable));

        await new VisionOcrFallbackService(analysis, "anthropic", "model-1")
            .ReadAsync("tenant-a", new byte[] { 1 }, "image/png", TestContext.Current.CancellationToken);

        Assert.Equal("anthropic", analysis.Request?.RunClientName);
        Assert.Equal("model-1", analysis.Request?.RunModelId);
    }

    private sealed class FakeAnalysis(ImageAnalysisResult result) : IImageAnalysisService
    {
        public int Calls { get; private set; }
        public string? ScopeTenant { get; private set; }
        public ImageAnalysisRequest? Request { get; private set; }

        public Task<ImageAnalysisResult> AnalyzeAsync(
            string tenantId, ReadOnlyMemory<byte> image, string contentType, string? question, string? runClientName, string? runModelId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(result);

        public Task<ImageAnalysisResult> AnalyzeManyAsync(ImageAnalysisRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Request = request;
            ScopeTenant = ModelCallUsageScope.Current?.TenantId;
            return Task.FromResult(result);
        }
    }
}

using System.Net;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

public sealed class RagIngestionRetryClassificationTests
{
    public static TheoryData<Exception> Deterministic => new()
    {
        new EmbeddingDimensionMismatchException(1536, 768),
        new NotSupportedException("no batch embeddings"),
        new LariException(LariErrorCategory.InvalidRequest, "bad"),
        new LariException(LariErrorCategory.Unauthorized, "denied"),
        new LariException(LariErrorCategory.ProviderQuotaExceeded, "out of quota"),
        new HttpRequestException("bad request", null, HttpStatusCode.BadRequest),
        new HttpRequestException("unauthorized", null, HttpStatusCode.Unauthorized),
        new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden)
    };

    public static TheoryData<Exception> Transient => new()
    {
        new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable),
        new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests),
        new TimeoutException("slow"),
        new IOException("connection reset"),
        new LariException(LariErrorCategory.RateLimited, "slow down")
    };

    [Theory]
    [MemberData(nameof(Deterministic))]
    public void ADeterministicFailureIsNotRetried(Exception exception) => Assert.False(RagIngestionRunner.IsRetryable(exception));

    [Theory]
    [MemberData(nameof(Transient))]
    public void ATransientFailureIsRetried(Exception exception) => Assert.True(RagIngestionRunner.IsRetryable(exception));

    [Fact]
    public void ADeterministicCauseWrappedByEntityExtractionStaysNotRetried()
        => Assert.False(RagIngestionRunner.IsRetryable(
            new EntityExtractionFailedException(new NotSupportedException("x"))));
}

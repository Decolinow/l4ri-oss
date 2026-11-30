using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Xunit;

namespace Lari.AI.Core.Tests.Shared.Errors;

public sealed class FailureClassificationTests
{
    [Fact]
    public void ACancellationIsNotAFailure()
    {
        Assert.Equal(FailureLogKind.Cancelled, FailureClassification.Classify(new OperationCanceledException()));
        Assert.Equal(FailureLogKind.Cancelled, FailureClassification.Classify(new TaskCanceledException()));
    }

    [Fact]
    public void AModuleThatIsOffOrNotConfiguredIsARefusal()
    {
        Assert.Equal(FailureLogKind.ModuleRefusal, FailureClassification.Classify(new ModuleNotEnabledException("rag")));
    }

    [Theory]
    [InlineData(LariErrorCategory.RateLimited)]
    [InlineData(LariErrorCategory.BudgetExceeded)]
    [InlineData(LariErrorCategory.ProviderQuotaExceeded)]
    [InlineData(LariErrorCategory.ProviderError)]
    public void AProviderOrRequestFailureIsOperational(LariErrorCategory category)
    {
        Assert.Equal(FailureLogKind.Operational, FailureClassification.Classify(new LariException(category, "x")));
    }

    [Fact]
    public void ATimeoutIsOperational()
        => Assert.Equal(FailureLogKind.Operational, FailureClassification.Classify(new TimeoutException()));

    [Fact]
    public void ADefectIsUnexpected()
    {
        Assert.Equal(FailureLogKind.Unexpected, FailureClassification.Classify(new InvalidOperationException("bug")));
        Assert.Equal(FailureLogKind.Unexpected, FailureClassification.Classify(new NullReferenceException()));
        Assert.Equal(FailureLogKind.Unexpected, FailureClassification.Classify(new LariException(LariErrorCategory.InternalError, "x")));
    }
}

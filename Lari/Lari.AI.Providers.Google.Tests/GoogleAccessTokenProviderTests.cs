using Lari.AI.Providers.Google.Media;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

public sealed class GoogleAccessTokenProviderTests
{
    [Fact]
    public async Task ACancelledToken_StopsBeforeTheCredentialsAreResolved()
    {
        // No application default credentials exist on a test host; reaching them would throw something else.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new GoogleAccessTokenProvider().GetAccessTokenAsync(cts.Token));
    }
}

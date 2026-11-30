using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.ZAI.Transport;
using System.Text;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests.Transport;

public class ZAIMaxLengthLimitingStreamTests
{
    [Fact]
    public async Task ThrowsOnceMaxBytesExceeded()
    {
        var payload = Encoding.UTF8.GetBytes(new string('a', 1_000));
        using var inner = new MemoryStream(payload);
        await using var limited = new MaxLengthLimitingStream(inner, maxBytes: 100);
        var buffer = new byte[64];

        await Assert.ThrowsAsync<LariException>(async () =>
        {
            int read;
            while ((read = await limited.ReadAsync(
                    buffer,
                    TestContext.Current.CancellationToken)) > 0)
            {
            }
        });
    }

    [Fact]
    public async Task AllowsReadingUpToTheLimit()
    {
        var payload = Encoding.UTF8.GetBytes(new string('a', 50));
        using var inner = new MemoryStream(payload);
        await using var limited = new MaxLengthLimitingStream(inner, maxBytes: 100);
        using var reader = new StreamReader(limited, Encoding.UTF8);

        var content = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);

        Assert.Equal(50, content.Length);
    }
}

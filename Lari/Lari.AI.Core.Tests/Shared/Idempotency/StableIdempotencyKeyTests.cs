using Lari.AI.Core.Shared.Idempotency;
using Xunit;

namespace Lari.AI.Core.Tests.Shared.Idempotency;

public class StableIdempotencyKeyTests
{
    [Fact]
    public void Digest_IsTheLowerCaseSha256HexOfTheUtf8Text()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", StableIdempotencyKey.Digest("abc"));
    }

    [Fact]
    public void Digest_IsDeterministic()
    {
        Assert.Equal(StableIdempotencyKey.Digest("same"), StableIdempotencyKey.Digest("same"));
        Assert.NotEqual(StableIdempotencyKey.Digest("a"), StableIdempotencyKey.Digest("b"));
    }
}

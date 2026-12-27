using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Memory.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class SecretPatternMemoryWriteGuardTests
{
    private static readonly SecretPatternMemoryWriteGuard Guard = new();

    [Theory]
    [InlineData("My key is sk-abcdefghijklmnopqrstuvwxyz123456")]
    [InlineData("use header Authorization: Bearer abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("-----BEGIN RSA PRIVATE KEY----- MIIE")]
    [InlineData("card 4111 1111 1111 1111 expires soon")]
    [InlineData("card 4111-1111-1111-1111")]
    public void RefusesSecrets(string text)
    {
        var reason = Guard.FindViolation("t", "u", text);

        Assert.NotNull(reason);
        Assert.DoesNotContain("4111", reason);
        Assert.DoesNotContain("sk-abc", reason);
    }

    [Theory]
    [InlineData("Prefers concise answers.")]
    [InlineData("Order number 1234567890123 shipped on Monday")]
    [InlineData("Phone 555 0100 and zip 12345")]
    [InlineData("The bearer of the news was late")]
    public void AllowsOrdinaryFacts(string text) => Assert.Null(Guard.FindViolation("t", "u", text));

    [Fact]
    public async Task SaveAsync_WithASecret_IsDeniedAndNothingReachesAnyBackend()
    {
        var backend = new StatefulMemoryBackend("first");
        var service = new CompositeMemoryService([backend], writeGuards: [Guard]);

        var error = await Assert.ThrowsAsync<LariException>(() => service.SaveAsync(
            "tenant-a",
            "user-1",
            new SaveMemoryCommand("Token sk-abcdefghijklmnopqrstuvwxyz123456", "session-1", "run-1", "preference", 3, "Remember it"),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.PolicyDenied, error.Category);
        Assert.Empty(backend.Stored);
    }

    [Fact]
    public async Task SaveAsync_WithASecretInTheReason_IsDenied()
    {
        var backend = new StatefulMemoryBackend("first");
        var service = new CompositeMemoryService([backend], writeGuards: [Guard]);

        await Assert.ThrowsAsync<LariException>(() => service.SaveAsync(
            "tenant-a",
            "user-1",
            new SaveMemoryCommand("Likes tea", "session-1", "run-1", "preference", 3, "Bearer abcdefghijklmnopqrstuvwxyz0123456789"),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(backend.Stored);
    }

    [Fact]
    public async Task SaveAsync_WithAnOrdinaryFact_StillSaves()
    {
        var backend = new StatefulMemoryBackend("first");
        var service = new CompositeMemoryService([backend], writeGuards: [Guard]);

        await service.SaveAsync(
            "tenant-a",
            "user-1",
            new SaveMemoryCommand("Likes tea", "session-1", "run-1", "preference", 3, "Stated by the user"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(backend.Stored);
    }
}

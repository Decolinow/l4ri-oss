using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class GenerationJobCancellationTests
{
    private static readonly GenerationJobHandle Handle = new("job-1", "test");

    [Fact]
    public async Task ACancelableClientIsAskedToCancelTheJob()
    {
        var client = new Cancelable();

        var accepted = await GenerationJobCancellation.TryCancelAsync(client, Handle);

        Assert.True(accepted);
        Assert.Equal(Handle, client.Cancelled);
    }

    [Fact]
    public async Task AClientWithoutTheCapabilityOrWithoutAHandleIsSkipped()
    {
        Assert.False(await GenerationJobCancellation.TryCancelAsync(new object(), Handle));
        Assert.False(await GenerationJobCancellation.TryCancelAsync(new Cancelable(), null));
    }

    [Fact]
    public async Task AFailingCancelNeverThrowsAndASlowOneIsCutAtTheDeadline()
    {
        Assert.False(await GenerationJobCancellation.TryCancelAsync(new Cancelable { Fail = true }, Handle));

        var slow = await GenerationJobCancellation.TryCancelAsync(new Cancelable { Hang = true }, Handle, TimeSpan.FromMilliseconds(50));

        Assert.False(slow);
    }

    private sealed class Cancelable : ICancelableGenerationClient
    {
        public GenerationJobHandle? Cancelled { get; private set; }

        public bool Fail { get; init; }

        public bool Hang { get; init; }

        public async Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new HttpRequestException("down");
            }

            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            Cancelled = handle;
        }
    }
}

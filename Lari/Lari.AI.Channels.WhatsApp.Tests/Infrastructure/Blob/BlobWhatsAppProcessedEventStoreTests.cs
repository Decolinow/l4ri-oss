using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure.Blob;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure.Blob;

/// <summary>Runs the shared <see cref="WhatsAppProcessedEventStoreContractTests"/> suite against <see cref="BlobWhatsAppProcessedEventStore"/>.</summary>
public sealed class BlobWhatsAppProcessedEventStoreTests : WhatsAppProcessedEventStoreContractTests, IDisposable
{
    private readonly List<string> _rootPaths = [];

    protected override IWhatsAppProcessedEventStore CreateStore()
    {
        var accessor = BlobStoreTestSupport.CreateAccessor(out var rootPath);
        _rootPaths.Add(rootPath);
        return new BlobWhatsAppProcessedEventStore(accessor);
    }

    public void Dispose() => BlobStoreTestSupport.DeleteAll(_rootPaths);
}

using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure.Blob;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure.Blob;

/// <summary>Runs the shared <see cref="WhatsAppInboxStoreContractTests"/> suite against <see cref="BlobWhatsAppWebhookInbox"/>.</summary>
public sealed class BlobWhatsAppWebhookInboxTests : WhatsAppInboxStoreContractTests, IDisposable
{
    private readonly List<string> _rootPaths = [];

    protected override (IWhatsAppWebhookInbox Inbox, IWhatsAppInboxStore Store) CreateStore()
    {
        var accessor = BlobStoreTestSupport.CreateAccessor(out var rootPath);
        _rootPaths.Add(rootPath);
        var inbox = new BlobWhatsAppWebhookInbox(accessor);
        return (inbox, inbox);
    }

    public void Dispose() => BlobStoreTestSupport.DeleteAll(_rootPaths);
}

using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure.Blob;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure.Blob;

/// <summary>
/// Test support for the blob-backed WhatsApp channel stores: builds
/// a <see cref="WhatsAppBlobStorageAccessor"/> backed by a real
/// <c>storage-local</c> provider rooted at a fresh temp directory per test,
/// No emulator/network dependency.
/// </summary>
internal static class BlobStoreTestSupport
{
    public static WhatsAppBlobStorageAccessor CreateAccessor(out string rootPath)
    {
        rootPath = Path.Combine(Path.GetTempPath(), $"lari-whatsapp-blob-tests-{Guid.NewGuid():N}");
        var storage = new LocalFileObjectStorage(
            Options.Create(new LocalStorageOptions { RootPath = rootPath }));
        return new WhatsAppBlobStorageAccessor(
            new FixedStorageUsageResolver(storage),
            Options.Create(new WhatsAppOptions()));
    }

    public static void DeleteAll(IEnumerable<string> rootPaths)
    {
        foreach (var rootPath in rootPaths)
        {
            try
            {
                Directory.Delete(rootPath, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class FixedStorageUsageResolver(IObjectStorage storage) : IStorageUsageResolver
    {
        public Task<IObjectStorage> ResolveAsync(
            string usage,
            string tenantId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(storage);
    }
}

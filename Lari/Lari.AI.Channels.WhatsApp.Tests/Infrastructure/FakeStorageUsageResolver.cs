using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

/// <summary>
/// Fake <see cref="IStorageUsageResolver"/> for testing that always returns
/// the provided storage instance.
/// </summary>
public sealed class FakeStorageUsageResolver(IObjectStorage storage) : IStorageUsageResolver
{
    private readonly IObjectStorage _storage = storage;

    public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_storage);
    }
}

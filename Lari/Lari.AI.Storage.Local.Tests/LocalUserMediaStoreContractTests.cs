using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.UserMedia;

namespace Lari.AI.Storage.Local.Tests;

/// <summary>The per-user media contract (owner-only, expiry, quota, ranges, keys) on the local disk provider.</summary>
public sealed class LocalUserMediaStoreContractTests : UserMediaStoreContractTests
{
    private string? _rootPath;

    protected override Task<IObjectStorage> CreateStorageAsync()
    {
        _rootPath = Path.Combine(Path.GetTempPath(), $"lari-user-media-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootPath);
        return Task.FromResult<IObjectStorage>(new LocalFileObjectStorage(Microsoft.Extensions.Options.Options.Create(new LocalStorageOptions { RootPath = _rootPath })));
    }

    protected override ValueTask DisposeStorageAsync()
    {
        if (_rootPath is not null && Directory.Exists(_rootPath))
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        return ValueTask.CompletedTask;
    }
}

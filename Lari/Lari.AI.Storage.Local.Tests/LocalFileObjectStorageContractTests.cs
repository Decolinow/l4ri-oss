using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;
using Microsoft.Extensions.Options;

namespace Lari.AI.Storage.Local.Tests;

public sealed class LocalFileObjectStorageContractTests : ObjectStorageContractTests
{
    private string? _rootPath;

    protected override Task<IObjectStorage?> CreateStorageAsync()
    {
        _rootPath = Path.Combine(Path.GetTempPath(), $"lari-storage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootPath);

        var options = Options.Create(new LocalStorageOptions { RootPath = _rootPath });
        return Task.FromResult<IObjectStorage?>(new LocalFileObjectStorage(options));
    }

    protected override ValueTask DisposeStorageAsync()
    {
        if (_rootPath is not null && Directory.Exists(_rootPath))
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
            }
            catch
            {
            }
        }

        return ValueTask.CompletedTask;
    }
}

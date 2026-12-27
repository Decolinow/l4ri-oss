using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Tests.Support;

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Resolves every tenant to one storage, records the usages asked for, and can refuse a tenant (a disabled module).</summary>
public sealed class FixedStorageUsageResolver(IObjectStorage storage) : IStorageUsageResolver
{
    public List<(string Usage, string TenantId)> Calls { get; } = [];

    public HashSet<string> FailingTenants { get; } = [];

    public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
    {
        Calls.Add((usage, tenantId));
        return FailingTenants.Contains(tenantId)
            ? throw new InvalidOperationException("The storage module is not enabled for this tenant.")
            : Task.FromResult(storage);
    }
}

/// <summary>Wraps a provider so reads are forward-only (like a cloud response stream) and a public URL can be switched on.</summary>
public sealed class ForwardOnlyObjectStorage(IObjectStorage inner) : IObjectStorage
{
    public string? PublicUrl { get; set; }

    public int PublicUrlCalls { get; private set; }

    public string ProviderName => inner.ProviderName;

    public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) => inner.PutAsync(obj, cancellationToken);

    public Task<string> PutAsync(Stream content, string key, string contentType, long sizeBytes, string? fileName = null, CancellationToken cancellationToken = default)
        => inner.PutAsync(content, key, contentType, sizeBytes, fileName, cancellationToken);

    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => inner.GetAsync(key, cancellationToken);

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => inner.ExistsAsync(key, cancellationToken);

    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var stream = await inner.OpenReadAsync(key, cancellationToken);
        return stream is null ? null : new ForwardOnlyStream(stream);
    }

    /// <summary>The ranges the store asked the provider for, as offset and length.</summary>
    public List<(long Offset, long? Length)> RangeCalls { get; } = [];

    public async Task<Stream?> OpenReadAsync(string key, long offset, long? length, CancellationToken cancellationToken)
    {
        RangeCalls.Add((offset, length));
        var stream = await inner.OpenReadAsync(key, offset, length, cancellationToken);
        return stream is null ? null : new ForwardOnlyStream(stream);
    }

    public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
    {
        PublicUrlCalls++;
        return Task.FromResult(PublicUrl);
    }

    private sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

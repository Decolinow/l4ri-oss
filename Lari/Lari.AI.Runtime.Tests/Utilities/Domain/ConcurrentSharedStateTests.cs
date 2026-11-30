using Lari.AI.Core.Integrations.Mcp;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Providers.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class ConcurrentSharedStateTests
{
    private const int Iterations = 500;

    [Fact]
    public async Task KeywordRetrievalBackend_ConcurrentIndexDeleteAndSearch_DoesNotThrow()
    {
        var backend = new InMemoryKeywordRetrievalBackend();
        var ct = TestContext.Current.CancellationToken;

        var writers = Enumerable.Range(0, 4).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; i < Iterations; i++)
            {
                var id = $"doc-{writer}-{i}";
                await backend.IndexAsync("docs", id, "alpha beta gamma delta", cancellationToken: ct);
                if (i % 3 == 0)
                {
                    await backend.DeleteAsync("docs", id, ct);
                }
            }
        }, ct));
        var readers = Enumerable.Range(0, 4).Select(reader => Task.Run(async () =>
        {
            for (var i = 0; i < Iterations; i++)
            {
                var results = await backend.SearchAsync("docs", "alpha beta", 10, ct);
                foreach (var result in results)
                {
                    _ = result.Id;
                }
            }
        }, ct));

        await Task.WhenAll(writers.Concat(readers));
    }

    [Fact]
    public async Task InMemoryProviderStore_ConcurrentUpsertDeleteAndList_DoesNotThrow()
    {
        var store = new InMemoryProviderStore();
        var ct = TestContext.Current.CancellationToken;

        var writers = Enumerable.Range(0, 4).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; i < Iterations; i++)
            {
                var name = $"provider-{writer}-{i}";
                await store.UpsertAsync(new ProviderConfiguration(name, "model-default"), ct);
                if (i % 2 == 0)
                {
                    await store.DeleteAsync(name, ct);
                }
            }
        }, ct));
        var readers = Enumerable.Range(0, 4).Select(reader => Task.Run(async () =>
        {
            for (var i = 0; i < Iterations; i++)
            {
                var providers = await store.ListAsync(ct);
                foreach (var provider in providers)
                {
                    _ = provider.Name;
                }

                _ = await store.GetAsync("provider-0-0", ct);
            }
        }, ct));

        await Task.WhenAll(writers.Concat(readers));
    }
}

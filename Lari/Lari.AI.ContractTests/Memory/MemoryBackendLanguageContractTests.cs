using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Memory;

/// <summary>
/// Plumbing of the language contracts: a backend built with the <c>Memory:FullText:Language</c> setting, owners and ids that no other test
/// of a shared durable store can collide with.
/// </summary>
public abstract class MemoryBackendLanguageContractBase : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private IMemoryBackend? _backend;
    private int _count;

    protected abstract MemoryFullTextLanguage Language { get; }

    protected abstract Task<IMemoryBackend?> CreateBackendAsync(MemoryFullTextOptions options);

    protected virtual ValueTask DisposeBackendAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _backend = await CreateBackendAsync(MemoryFullTextOptions.For(Language));

    public ValueTask DisposeAsync() => DisposeBackendAsync();

    protected string RunMarker { get; } = $"l{Guid.NewGuid():N}";

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected IMemoryBackend RequireBackend()
    {
        if (_backend is null)
        {
            Assert.Skip("The memory backend is not available in this environment.");
        }

        return _backend;
    }

    /// <summary>Saves <paramref name="content"/> for a fresh owner and returns the ids the query finds (the saved id is <c>hit</c>).</summary>
    protected async Task<IReadOnlyList<string>> FindAsync(string content, string query)
    {
        var backend = RequireBackend();
        var suffix = $"{RunMarker}-{Interlocked.Increment(ref _count)}";
        var (tenant, user, id) = ($"tenant-{suffix}", $"user-{suffix}", $"{RunMarker}-m{_count}");
        await backend.SaveAsync(new UserMemory(id, content, tenant, user, "s1", "run", "fact", 3, "why", T0), Ct);
        var found = await backend.SearchAsync(tenant, user, query, null, 5, Ct);
        return found.Select(result => result.Id == id ? "hit" : result.Id).ToArray();
    }
}

/// <summary>
/// What a full-text tier set to <c>portuguese</c> must do: ignore accents in both directions, fold plurals and not match on stop words.
/// Derived classes build the backend; the database ones skip when no database is reachable.
/// </summary>
public abstract class PortugueseMemoryBackendContractTests : MemoryBackendLanguageContractBase
{
    protected override MemoryFullTextLanguage Language => MemoryFullTextLanguage.Portuguese;

    [Fact]
    public async Task AnUnaccentedQuery_FindsAnAccentedMemory()
        => Assert.Equal(["hit"], await FindAsync("A reunião é uma ação importante do projeto Zefiro", "acao reuniao zefiro"));

    [Fact]
    public async Task AnAccentedQuery_FindsAnUnaccentedMemory()
        => Assert.Equal(["hit"], await FindAsync("Voce prefere cafe no projeto Zefiro", "café Zefiro você"));

    [Fact]
    public async Task ASingularMemory_IsFoundByThePluralQuery()
        => Assert.Equal(["hit"], await FindAsync("O cachorro de Zefiro se chama Thor", "cachorros"));

    [Fact]
    public async Task APluralMemory_IsFoundByTheSingularQuery()
        => Assert.Equal(["hit"], await FindAsync("Os cachorros de Zefiro gostam de passear", "cachorro"));

    [Fact]
    public async Task AQueryOfOnlyStopWords_FindsNothing()
        => Assert.Empty(await FindAsync("O gato de Zefiro dorme em casa", "o de em para"));

    [Fact]
    public async Task ExactWords_StillMatch()
        => Assert.Equal(["hit"], await FindAsync("zefiro quartzo", "zefiro"));
}

/// <summary>What a full-text tier set to <c>english</c> must do: fold plurals, ignore accents and not match on stop words.</summary>
public abstract class EnglishMemoryBackendContractTests : MemoryBackendLanguageContractBase
{
    protected override MemoryFullTextLanguage Language => MemoryFullTextLanguage.English;

    [Fact]
    public async Task ASingularMemory_IsFoundByThePluralQuery()
        => Assert.Equal(["hit"], await FindAsync("The dog of Zephyr likes long walks", "dogs"));

    [Fact]
    public async Task APluralMemory_IsFoundByTheSingularQuery()
        => Assert.Equal(["hit"], await FindAsync("Zephyr keeps three cats at home", "cat"));

    [Fact]
    public async Task AQueryOfOnlyStopWords_FindsNothing()
        => Assert.Empty(await FindAsync("The cat of Zephyr sleeps at home", "the of at"));

    [Fact]
    public async Task AccentedLoanWords_AreFoundWithoutTheAccent()
        => Assert.Equal(["hit"], await FindAsync("Zephyr prefers the cafe near the old resume", "café résumé"));

    [Fact]
    public async Task ExactWords_StillMatch()
        => Assert.Equal(["hit"], await FindAsync("zephyr quartz", "zephyr"));
}

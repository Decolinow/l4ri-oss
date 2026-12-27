using System.Collections.Concurrent;
using Lari.AI.Core.Retrieval.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>Query vectors kept for a short time, shared by the generators one factory creates. Safe for concurrent use.</summary>
internal sealed class QueryEmbeddingCache(TimeSpan lifetime, TimeProvider? timeProvider = null, int capacity = 512)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Scope, string Text), (Embedding<float> Embedding, DateTimeOffset Expires)> _entries = new();

    public bool TryGet(string scope, string text, out Embedding<float> embedding)
    {
        if (_entries.TryGetValue((scope, text), out var entry) && entry.Expires > _time.GetUtcNow())
        {
            embedding = entry.Embedding;
            return true;
        }

        embedding = null!;
        return false;
    }

    public void Set(string scope, string text, Embedding<float> embedding)
    {
        var now = _time.GetUtcNow();
        if (_entries.Count >= capacity)
        {
            foreach (var expired in _entries.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToList())
            {
                _entries.TryRemove(expired, out _);
            }

            if (_entries.Count >= capacity)
            {
                _entries.Clear();
            }
        }

        _entries[(scope, text)] = (embedding, now + lifetime);
    }
}

/// <summary>
/// Answers a single query text already embedded for the same scope and model from <see cref="QueryEmbeddingCache"/>. Documents and
/// batches always reach the provider.
/// </summary>
internal sealed class CachingEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> inner,
    QueryEmbeddingCache cache,
    string scope)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    private const string CachedProperty = "lari.cached";

    /// <summary>Whether the vectors came from the cache, so no provider call was made.</summary>
    public static bool IsCached(GeneratedEmbeddings<Embedding<float>> embeddings)
        => embeddings.AdditionalProperties?.ContainsKey(CachedProperty) == true;

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var texts = values as IReadOnlyList<string> ?? values.ToList();
        object? task = null;
        options?.AdditionalProperties?.TryGetValue(EmbeddingTask.OptionKey, out task);
        if (texts.Count != 1 || task as string != EmbeddingTask.Query)
        {
            return await base.GenerateAsync(texts, options, cancellationToken);
        }

        var metadata = InnerGenerator.GetService(typeof(EmbeddingGeneratorMetadata)) as EmbeddingGeneratorMetadata;
        var key = $"{scope}|{options!.ModelId ?? metadata?.DefaultModelId}|{options.Dimensions}";
        if (cache.TryGet(key, texts[0], out var hit))
        {
            return new GeneratedEmbeddings<Embedding<float>>([hit])
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [CachedProperty] = true }
            };
        }

        var generated = await base.GenerateAsync(texts, options, cancellationToken);
        if (generated.Count == 1)
        {
            cache.Set(key, texts[0], generated[0]);
        }

        return generated;
    }
}

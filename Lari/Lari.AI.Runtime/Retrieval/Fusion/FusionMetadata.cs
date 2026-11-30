namespace Lari.AI.Runtime.Retrieval.Fusion;

/// <summary>
/// Merges the metadata of one chunk found by several sources. The source seen first keeps its values; keys it lacks are
/// filled from the others, so a sparse keyword or graph hit cannot hide the document keys (title, fileName, chunkIndex)
/// that the vector hit of the same chunk carries. The inputs are never changed.
/// </summary>
internal static class FusionMetadata
{
    public static IDictionary<string, object>? Merge(IDictionary<string, object>? primary, IDictionary<string, object>? other)
    {
        if (other is null || other.Count == 0)
        {
            return primary;
        }

        if (primary is null)
        {
            return other;
        }

        Dictionary<string, object>? merged = null;
        foreach (var (key, value) in other)
        {
            if (value is null || primary.ContainsKey(key))
            {
                continue;
            }

            merged ??= new Dictionary<string, object>(primary);
            merged[key] = value;
        }

        return merged ?? primary;
    }
}

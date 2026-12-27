namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Fits whole items (passages, memories, matches) into the size one tool result may carry, so a result is never cut in the
/// middle of an item and the caller can ask for the rest with an offset.
/// </summary>
internal static class ToolResultBudget
{
    /// <summary>
    /// The characters of items one result carries: below the default inline limit of a tool result, which leaves room for the
    /// framing text around the items.
    /// </summary>
    public const int DefaultItemCharacters = 14_000;

    /// <summary>
    /// How many items from <paramref name="offset"/> on fit in <paramref name="budget"/> characters. At least one item is taken
    /// when any remains, however large it is: an oversized item is saved to a readable file by the output materializer instead
    /// of being dropped.
    /// </summary>
    public static int CountThatFit(IReadOnlyList<int> sizes, int offset, int budget = DefaultItemCharacters)
    {
        var used = 0;
        var count = 0;
        for (var index = Math.Max(0, offset); index < sizes.Count; index++)
        {
            if (count > 0 && used + sizes[index] > budget)
            {
                break;
            }

            used += sizes[index];
            count++;
        }

        return count;
    }
}

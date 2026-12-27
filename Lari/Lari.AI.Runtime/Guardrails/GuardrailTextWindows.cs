namespace Lari.AI.Runtime.Guardrails;

/// <summary>Cuts a long text into overlapping windows, so a model that reads a limited length still sees all of it.</summary>
internal static class GuardrailTextWindows
{
    public static IReadOnlyList<string> Split(string text, int size, int overlap, int maxWindows)
    {
        size = Math.Max(2, size);
        if (text.Length <= size)
        {
            return [text];
        }

        overlap = Math.Clamp(overlap, 0, size - 2);
        maxWindows = Math.Max(1, maxWindows);
        var windows = new List<string>();
        for (var start = 0; ;)
        {
            var end = Math.Min(text.Length, start + size);
            // A surrogate pair stays whole.
            if (end < text.Length && char.IsHighSurrogate(text[end - 1]))
            {
                end--;
            }

            windows.Add(text[start..end]);
            if (end == text.Length)
            {
                break;
            }

            var next = Math.Max(start + 1, end - overlap);
            start = char.IsLowSurrogate(text[next]) ? next + 1 : next;
        }

        if (windows.Count > maxWindows)
        {
            // What was added at the end of a long document is read even when the middle is not.
            windows.RemoveRange(maxWindows - 1, windows.Count - maxWindows);
        }

        return windows;
    }
}

using Lari.AI.Core.Documents.Domain;
using System.Text;

namespace Lari.AI.Documents;

/// <summary>The one place that renders a <see cref="ListBlock"/> as Markdown lines, shared by the visitor and the chunker.</summary>
internal static class MarkdownLists
{
    private const int MaxDepth = 8;

    /// <summary>
    /// Appends one line per item: <c>- item</c> or <c>1. item</c>, indented by two spaces for each nesting level. Ordered
    /// items are numbered per level, a nested list starts again at 1 under each parent, and the top level starts at
    /// <see cref="ListBlock.StartAt"/>. A flat list renders exactly as it always did.
    /// </summary>
    public static void Append(ListBlock list, StringBuilder sb)
    {
        var counters = new int[MaxDepth + 1];
        for (var i = 0; i < list.Items.Count; i++)
        {
            var level = list.Levels is { } levels && i < levels.Count ? Math.Clamp(levels[i], 0, MaxDepth) : 0;
            for (var deeper = level + 1; deeper < counters.Length; deeper++)
            {
                counters[deeper] = 0;
            }

            counters[level]++;
            sb.Append(' ', level * 2);
            if (list.IsOrdered)
            {
                var number = level == 0 ? list.StartAt + counters[0] - 1 : counters[level];
                sb.Append(number).Append(". ");
            }
            else
            {
                sb.Append("- ");
            }

            sb.AppendLf(list.Items[i]);
        }
    }
}

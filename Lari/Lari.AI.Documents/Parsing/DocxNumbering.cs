using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Lari.AI.Documents;

/// <summary>
/// The list definitions of a Word package: which abstract list a <c>numId</c> uses and whether a level is a bullet or a
/// counter. A reference that cannot be resolved (no numbering part, unknown id) is reported as a bullet, which is how every
/// list was read before levels and numbering were resolved.
/// </summary>
internal sealed class DocxNumbering
{
    private readonly Dictionary<int, int> _abstractOfNum;
    private readonly Dictionary<(int Abstract, int Level), LevelInfo> _levels;
    private readonly Dictionary<(int Num, int Level), LevelInfo> _overrides;

    private DocxNumbering(
        Dictionary<int, int> abstractOfNum,
        Dictionary<(int, int), LevelInfo> levels,
        Dictionary<(int, int), LevelInfo> overrides)
    {
        _abstractOfNum = abstractOfNum;
        _levels = levels;
        _overrides = overrides;
    }

    public static DocxNumbering Load(MainDocumentPart main)
    {
        var abstractOfNum = new Dictionary<int, int>();
        var levels = new Dictionary<(int, int), LevelInfo>();
        var overrides = new Dictionary<(int, int), LevelInfo>();

        if (main.NumberingDefinitionsPart?.Numbering is { } numbering)
        {
            foreach (var definition in numbering.Elements<W.AbstractNum>())
            {
                if (definition.AbstractNumberId?.Value is not { } abstractId) continue;
                foreach (var level in definition.Elements<W.Level>())
                {
                    levels[(abstractId, level.LevelIndex?.Value ?? 0)] = ToInfo(level);
                }
            }

            foreach (var instance in numbering.Elements<W.NumberingInstance>())
            {
                if (instance.NumberID?.Value is not { } numId || instance.AbstractNumId?.Val?.Value is not { } abstractId) continue;
                abstractOfNum[numId] = abstractId;
                foreach (var over in instance.Elements<W.LevelOverride>())
                {
                    if (over.Level is { } level)
                    {
                        overrides[(numId, over.LevelIndex?.Value ?? 0)] = ToInfo(level);
                    }
                }
            }
        }

        return new DocxNumbering(abstractOfNum, levels, overrides);
    }


    public bool IsOrdered(int numId, int level) => Describe(numId, level).Ordered;

    /// <summary>The number of the first item of the level (<c>w:start</c>, 1 when absent).</summary>
    public int StartOf(int numId, int level) => Describe(numId, level).Start;

    private LevelInfo Describe(int numId, int level)
    {
        if (_overrides.TryGetValue((numId, level), out var over)) return over;
        if (_abstractOfNum.TryGetValue(numId, out var abstractId) && _levels.TryGetValue((abstractId, level), out var info)) return info;
        return new LevelInfo(false, 1);
    }

    private static LevelInfo ToInfo(W.Level level)
    {
        var format = level.NumberingFormat?.Val?.Value;
        var ordered = format is not null && format != W.NumberFormatValues.Bullet && format != W.NumberFormatValues.None;
        return new LevelInfo(ordered, level.StartNumberingValue?.Val?.Value ?? 1);
    }

    private readonly record struct LevelInfo(bool Ordered, int Start);
}

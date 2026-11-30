using ExcelDataReader;
using System.Globalization;
using System.Text;

namespace Lari.AI.Documents;

/// <summary>
/// Renders a cell value the way the cell shows it, with the number format of the cell, and always with the invariant
/// culture: the same workbook gives the same text on every host (the default <c>ToString()</c> of a date or a number
/// follows the culture of the thread, so a server in pt-BR and one in en-US indexed different text for one file).
/// Formats that are not understood fall back to the plain value ("General" style), never to an error.
/// </summary>
public static class ExcelValueFormatter
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>Renders one cell value as the text a reader sees.</summary>
    /// <param name="value">The cell value as ExcelDataReader returned it; <see langword="null"/> gives an empty string.</param>
    /// <param name="numberFormat">The number format string of the cell, or <see langword="null"/> when it has none (the value is then shown in the general style).</param>
    /// <returns>
    /// The text: strings as they are, booleans as <c>TRUE</c>/<c>FALSE</c>, dates and numbers according to <paramref name="numberFormat"/> in the invariant culture,
    /// durations as <c>h:mm:ss</c> with the hours counted past 24, and error cells as their Excel code (<c>#N/A</c>, <c>#REF!</c> and so on).
    /// </returns>
    public static string Format(object? value, string? numberFormat)
    {
        switch (value)
        {
            case null:
                return "";
            case string text:
                return text;
            case bool flag:
                return flag ? "TRUE" : "FALSE";
            case DateTime date:
                return FormatDate(date, numberFormat);
            case TimeSpan span:
                return $"{(long)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";
            case CellError error:
                return ErrorText(error);
            case double number:
                return FormatNumber(number, numberFormat);
            case float or decimal or int or long or short or byte or sbyte or uint or ulong or ushort:
                return FormatNumber(Convert.ToDouble(value, Invariant), numberFormat);
            default:
                return Convert.ToString(value, Invariant) ?? "";
        }
    }

    private static string ErrorText(CellError error) => error switch
    {
        CellError.DIV0 => "#DIV/0!",
        CellError.NA => "#N/A",
        CellError.NAME => "#NAME?",
        CellError.NULL => "#NULL!",
        CellError.NUM => "#NUM!",
        CellError.REF => "#REF!",
        CellError.VALUE => "#VALUE!",
        _ => "#ERROR!"
    };

    // ---- dates --------------------------------------------------------------------------------------------------

    private static string FormatDate(DateTime date, string? format)
    {
        var pattern = format is null ? null : ToDotNetDatePattern(FirstSection(format));
        if (pattern is null)
        {
            return date.TimeOfDay == TimeSpan.Zero
                ? date.ToString("yyyy-MM-dd", Invariant)
                : date.ToString("yyyy-MM-dd HH:mm:ss", Invariant);
        }

        return date.ToString(pattern, Invariant);
    }

    // Returns null when the format holds no date or time token (then the value is shown in ISO form).
    internal static string? ToDotNetDatePattern(string section)
    {
        var tokens = Tokenize(section);
        var hasMeridian = tokens.Any(t => t.Kind == TokenKind.Meridian);
        var any = false;
        var result = new StringBuilder();

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            switch (token.Kind)
            {
                case TokenKind.Literal:
                    result.Append(token.Text.Length == 1 && " -.,:/".Contains(token.Text[0]) ? token.Text : Quote(token.Text));
                    break;
                case TokenKind.Meridian:
                    result.Append("tt");
                    any = true;
                    break;
                case TokenKind.Letter:
                    any = true;
                    var count = token.Text.Length;
                    switch (token.Text[0])
                    {
                        case 'y':
                            result.Append(count <= 2 ? "yy" : "yyyy");
                            break;
                        case 'd':
                            result.Append(count switch { 1 => "d", 2 => "dd", 3 => "ddd", _ => "dddd" });
                            break;
                        case 'h':
                            result.Append(hasMeridian ? (count == 1 ? "h" : "hh") : (count == 1 ? "H" : "HH"));
                            break;
                        case 's':
                            result.Append(count == 1 ? "s" : "ss");
                            break;
                        case 'm':
                            result.Append(IsMinute(tokens, i) ? (count == 1 ? "m" : "mm") : count switch { 1 => "M", 2 => "MM", 3 => "MMM", _ => "MMMM" });
                            break;
                        default:
                            result.Append(Quote(token.Text));
                            break;
                    }

                    break;
            }
        }

        return any ? result.ToString() : null;
    }

    // "m" after an hour, or before a second, is minutes; anywhere else it is the month.
    private static bool IsMinute(List<Token> tokens, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (tokens[i].Kind == TokenKind.Letter) return tokens[i].Text[0] == 'h';
        }

        for (var i = index + 1; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Letter) return tokens[i].Text[0] == 's';
        }

        return false;
    }

    private static string Quote(string literal) => "'" + literal.Replace("'", "\\'") + "'";

    private enum TokenKind { Literal, Letter, Meridian }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string section)
    {
        var tokens = new List<Token>();
        for (var i = 0; i < section.Length;)
        {
            var c = section[i];
            if (c == '"')
            {
                var end = section.IndexOf('"', i + 1);
                if (end < 0) end = section.Length;
                tokens.Add(new Token(TokenKind.Literal, section[(i + 1)..end]));
                i = end + 1;
            }
            else if (c == '\\' && i + 1 < section.Length)
            {
                tokens.Add(new Token(TokenKind.Literal, section[i + 1].ToString()));
                i += 2;
            }
            else if (c is '_' or '*')
            {
                if (c == '_' && i + 1 < section.Length) tokens.Add(new Token(TokenKind.Literal, " "));
                i += 2;
            }
            else if (c == '[')
            {
                var end = section.IndexOf(']', i);
                if (end < 0) end = section.Length - 1;
                var inner = section[(i + 1)..end];
                // [h] [mm] [ss] are elapsed-time forms of the same fields; colours, conditions and locales are dropped.
                if (inner.Length > 0 && inner.All(ch => char.ToLowerInvariant(ch) is 'h' or 'm' or 's'))
                {
                    tokens.Add(new Token(TokenKind.Letter, inner.ToLowerInvariant()));
                }

                i = end + 1;
            }
            else if (section.AsSpan(i).StartsWith("AM/PM", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(new Token(TokenKind.Meridian, "AM/PM"));
                i += 5;
            }
            else if (section.AsSpan(i).StartsWith("A/P", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(new Token(TokenKind.Meridian, "A/P"));
                i += 3;
            }
            else if (char.ToLowerInvariant(c) is 'y' or 'm' or 'd' or 'h' or 's')
            {
                var lower = char.ToLowerInvariant(c);
                var start = i;
                while (i < section.Length && char.ToLowerInvariant(section[i]) == lower) i++;
                tokens.Add(new Token(TokenKind.Letter, new string(lower, i - start)));
            }
            else if (c == '.' && i + 1 < section.Length && section[i + 1] == '0')
            {
                // Fractions of a second ("ss.00"): not shown.
                i++;
                while (i < section.Length && section[i] == '0') i++;
            }
            else
            {
                tokens.Add(new Token(TokenKind.Literal, c.ToString()));
                i++;
            }
        }

        return tokens;
    }

    // ---- numbers ------------------------------------------------------------------------------------------------

    private static string General(double value) => value.ToString("G15", Invariant);

    internal static string FormatNumber(double value, string? format)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return General(value);
        if (string.IsNullOrWhiteSpace(format) || format.Equals("General", StringComparison.OrdinalIgnoreCase) || format == "@")
        {
            return General(value);
        }

        var sections = SplitSections(format);
        var index = value < 0 && sections.Count >= 2 ? 1 : value == 0 && sections.Count >= 3 ? 2 : 0;
        var section = sections[index];
        var negativeSign = value < 0 && index == 0;
        if (section.Trim().Equals("General", StringComparison.OrdinalIgnoreCase)) return General(value);

        // A date format on a number that the reader did not convert: show the plain number.
        if (!TryParseNumberSection(section, out var parsed)) return General(value);

        var magnitude = Math.Abs(value);
        if (parsed.Scientific is { } scientific)
        {
            return (negativeSign ? "-" : "") + parsed.Prefix + magnitude.ToString(scientific, Invariant) + parsed.Suffix;
        }

        if (parsed.Percent) magnitude *= 100;
        var rounded = Math.Round(magnitude, parsed.MaxDecimals, MidpointRounding.AwayFromZero);
        var body = rounded.ToString((parsed.Grouping ? "#,##0" : "0") + (parsed.MaxDecimals > 0 ? "." + new string('0', parsed.MaxDecimals) : ""), Invariant);

        if (parsed.MaxDecimals > parsed.MinDecimals)
        {
            // "0.##": optional decimals are dropped from the right when they are zero.
            var point = body.IndexOf('.');
            var keep = body.Length;
            while (keep > point + 1 + parsed.MinDecimals && body[keep - 1] == '0') keep--;
            body = body[..keep].TrimEnd('.');
        }

        if (!parsed.Grouping && parsed.MinIntegerDigits > 1)
        {
            var point = body.IndexOf('.');
            var integer = point < 0 ? body : body[..point];
            body = integer.PadLeft(parsed.MinIntegerDigits, '0') + (point < 0 ? "" : body[point..]);
        }
        else if (parsed.MinIntegerDigits == 0 && body.StartsWith('0') && (rounded < 1))
        {
            body = body.Length > 1 ? body[1..] : "";
        }

        var isZero = rounded == 0;
        return (negativeSign && !isZero ? "-" : "") + parsed.Prefix + body + parsed.Suffix;
    }

    private readonly record struct NumberSection(
        string Prefix, string Suffix, bool Percent, bool Grouping, int MinIntegerDigits, int MinDecimals, int MaxDecimals, string? Scientific);

    private static bool TryParseNumberSection(string section, out NumberSection result)
    {
        result = default;
        var prefix = new StringBuilder();
        var suffix = new StringBuilder();
        var pattern = new StringBuilder();
        var percent = false;
        var state = 0; // 0 before the digits, 1 inside, 2 after

        for (var i = 0; i < section.Length;)
        {
            var c = section[i];
            string? literal = null;
            var consumed = 1;

            if (c == '"')
            {
                var end = section.IndexOf('"', i + 1);
                if (end < 0) end = section.Length;
                literal = section[(i + 1)..end];
                consumed = end + 1 - i;
            }
            else if (c == '\\' && i + 1 < section.Length)
            {
                literal = section[i + 1].ToString();
                consumed = 2;
            }
            else if (c == '_')
            {
                literal = " ";
                consumed = 2;
            }
            else if (c == '*')
            {
                literal = "";
                consumed = 2;
            }
            else if (c == '[')
            {
                var end = section.IndexOf(']', i);
                if (end < 0) return false;
                var inner = section[(i + 1)..end];
                // [$€-407] holds the currency symbol before the locale id; colours and conditions are dropped.
                literal = inner.StartsWith('$') ? inner[1..].Split('-')[0] : "";
                consumed = end + 1 - i;
            }
            else if (c == '%')
            {
                percent = true;
                literal = "%";
            }
            else if (c is '0' or '#' or '?' || (state == 1 && c is '.' or ','))
            {
                if (state == 2) return false;
                state = 1;
                pattern.Append(c);
                i += consumed;
                continue;
            }
            else if (state == 1 && c is 'E' or 'e' && i + 1 < section.Length && section[i + 1] is '+' or '-')
            {
                var exponent = i + 2;
                while (exponent < section.Length && section[exponent] == '0') exponent++;
                pattern.Append("E+").Append('0', Math.Max(1, exponent - i - 2));
                i = exponent;
                state = 2;
                continue;
            }
            else if (char.IsLetter(c))
            {
                // A letter that is not a known token: a date, a fraction or a text format.
                return false;
            }
            else
            {
                literal = c.ToString();
            }

            (state == 0 ? prefix : suffix).Append(literal);
            if (state == 1) state = 2;
            i += consumed;
        }

        var text = pattern.ToString();
        if (text.Length == 0) return false;

        var scientific = text.Contains('E') ? text.Replace("?", "#") : null;
        if (scientific is not null)
        {
            result = new NumberSection(prefix.ToString(), suffix.ToString(), percent, false, 1, 0, 0, scientific);
            return true;
        }

        var point = text.IndexOf('.');
        var integerPart = point < 0 ? text : text[..point];
        var decimalPart = point < 0 ? "" : text[(point + 1)..];
        var grouping = integerPart.Contains(',');
        var minInteger = integerPart.Count(ch => ch == '0');
        var maxDecimals = decimalPart.Count(ch => ch is '0' or '#' or '?');
        var minDecimals = decimalPart.Count(ch => ch == '0');
        result = new NumberSection(prefix.ToString(), suffix.ToString(), percent, grouping, minInteger, minDecimals, maxDecimals, null);
        return true;
    }

    private static string FirstSection(string format) => SplitSections(format)[0];

    private static List<string> SplitSections(string format)
    {
        var sections = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in format)
        {
            if (c == '"') quoted = !quoted;
            if (c == ';' && !quoted)
            {
                sections.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        sections.Add(current.ToString());
        return sections;
    }
}

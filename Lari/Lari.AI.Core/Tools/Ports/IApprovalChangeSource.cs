using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>One value an approval would change: what the record holds now and what the call would write.</summary>
public sealed record ApprovalChange(string Field, string? Before, string? After);

/// <summary>
/// Tells the person who approves a call that edits a stored record what it changes. The values come from the store, never from the model.
/// An implementation applies the access rules of its records to <see cref="ToolInvocationContext.UserId"/>, the person who reads the
/// approval, and answers null when that person may not see the record or it cannot be read.
/// </summary>
public interface IApprovalChangeSource
{
    /// <summary>Whether this source can show what a call of <paramref name="toolName"/> changes.</summary>
    bool Handles(string toolName);

    /// <summary>The values the call would change, or null when the person who reads the approval may not see the record.</summary>
    ValueTask<IReadOnlyList<ApprovalChange>?> ReadAsync(ToolInvocationContext context, CancellationToken cancellationToken);
}

/// <summary>Reads the changes of a call from the registered <see cref="IApprovalChangeSource"/>s.</summary>
public static class ApprovalChanges
{
    private const int MaxValueLength = 2000;

    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>
    /// The differences between a stored record and the arguments of the call that edits it. Each of <paramref name="arguments"/> is matched to
    /// the property of the same name, without a <c>Json</c> suffix. With <paramref name="replacesAll"/> the call writes the whole record, so an
    /// argument that was not sent shows its value being cleared. A null <paramref name="current"/> is a record that does not exist yet.
    /// </summary>
    public static IReadOnlyList<ApprovalChange> Compare(object? current, string argumentsJson, IReadOnlyList<string> arguments, bool replacesAll = false)
    {
        var stored = current is null ? null : JsonSerializer.SerializeToNode(current, current.GetType(), RecordJson) as JsonObject;
        var sent = JsonNode.Parse(argumentsJson) as JsonObject;
        var changes = new List<ApprovalChange>();
        foreach (var argument in arguments)
        {
            var field = argument.EndsWith("Json", StringComparison.Ordinal) ? argument[..^4] : argument;
            var value = Member(sent, argument);
            if (value is JsonValue text && text.TryGetValue(out string? raw))
            {
                if (string.IsNullOrEmpty(raw)) value = null;
                else if (field != argument) value = Parse(raw);
            }

            if (value is null && !replacesAll) continue;
            var before = Show(Member(stored, field));
            var after = Show(value);
            if (!string.Equals(before, after, StringComparison.Ordinal)) changes.Add(new ApprovalChange(field, before, after));
        }

        return changes;
    }

    /// <summary>The text argument of the call with that name, or null.</summary>
    public static string? Argument(string argumentsJson, string name)
        => Member(JsonNode.Parse(argumentsJson) as JsonObject, name)?.ToString();

    private static JsonNode? Member(JsonObject? source, string name)
        => source?.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static JsonNode? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return JsonValue.Create(json);
        }
    }

    // One readable form for both sides, so that a date, an amount or an id written two ways does not count as a change.
    private static string? Show(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonArray array:
                return array.Count == 0 ? null : string.Join(", ", array.Select(Show));
            case JsonObject single when single.Count == 1 && Member(single, "value") is { } id:
                return Show(id);
            case JsonObject map:
                return string.Join("; ", map.Where(pair => pair.Value is not null)
                    .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => $"{pair.Key.ToLowerInvariant()}: {Show(pair.Value)}"));
        }

        if (node.GetValueKind() == JsonValueKind.Number)
        {
            return decimal.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number.ToString("0.############", CultureInfo.InvariantCulture)
                : node.ToJsonString();
        }

        var written = node.ToString().Trim();
        if (written.Length == 0) return null;
        if (written.Length > 10 && written[4] == '-' && written.AsSpan(10).StartsWith("T00:00:00")) return written[..10];
        return written.Length == 8 && written[2] == ':' && written.EndsWith(":00", StringComparison.Ordinal) ? written[..5] : written;
    }

    /// <summary>The redacted changes of the call, or null when no source handles the tool or the record cannot be read.</summary>
    public static async ValueTask<IReadOnlyList<ApprovalChange>?> ReadAsync(
        IEnumerable<IApprovalChangeSource>? sources, ToolInvocationContext context, CancellationToken cancellationToken)
    {
        var source = sources?.FirstOrDefault(candidate => candidate.Handles(context.ToolName));
        if (source is null) return null;
        try
        {
            var changes = await source.ReadAsync(context, cancellationToken).ConfigureAwait(false);
            return changes?.Select(change => SensitiveText.IsSensitiveName(change.Field)
                ? new ApprovalChange(change.Field, SensitiveText.Mask, SensitiveText.Mask)
                : new ApprovalChange(change.Field, Clean(change.Before), Clean(change.After))).ToList();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A preview never stops an approval from being asked: the card then shows the arguments only and says so.
            return null;
        }
    }

    private static string? Clean(string? value) => value is null ? null : SensitiveText.RedactAndCap(value, MaxValueLength).Text;
}

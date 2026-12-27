using System.Text.Json.Nodes;

namespace Lari.AI.Testing.FakeHomeAssistant;

/// <summary>An entity of the fake home. Instances are snapshots: change the home with <see cref="FakeHomeAssistantServer.SetState"/>.</summary>
public sealed record FakeHomeEntity(string EntityId, string State)
{
    public JsonObject Attributes { get; init; } = [];

    public string? AreaId { get; init; }

    public string Platform { get; init; } = "demo";

    /// <summary><c>config</c>, <c>diagnostic</c> or <c>null</c>.</summary>
    public string? Category { get; init; }

    public bool Hidden { get; init; }

    /// <summary>A disabled entity is left out of the registry list and has no state.</summary>
    public bool Disabled { get; init; }

    public DateTimeOffset LastChanged { get; init; }

    public DateTimeOffset LastUpdated { get; init; }

    public string ContextId { get; init; } = string.Empty;

    public string Domain => EntityId[..EntityId.IndexOf('.', StringComparison.Ordinal)];
}

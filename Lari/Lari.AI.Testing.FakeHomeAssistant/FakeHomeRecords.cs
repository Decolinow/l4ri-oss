using System.Text.Json.Nodes;

namespace Lari.AI.Testing.FakeHomeAssistant;

/// <summary>One HTTP request the fake received, including WebSocket upgrades.</summary>
public sealed record FakeHomeRequest(string Method, string Path, string Query, string? Authorization, string Body);

/// <summary>Which API an action was called through.</summary>
public enum FakeHomeTransport
{
    Rest,
    WebSocket
}

/// <summary>One action the fake accepted. <see cref="Data"/> does not include the targeted entity ids.</summary>
public sealed record FakeHomeServiceCall(
    FakeHomeTransport Transport,
    string Domain,
    string Service,
    IReadOnlyList<string> EntityIds,
    JsonObject Data,
    bool ReturnResponse);

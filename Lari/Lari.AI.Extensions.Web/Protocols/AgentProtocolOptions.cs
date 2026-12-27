namespace Lari.AI.Extensions.Web.Protocols;

/// <summary>
/// Settings of the two protocol endpoints that expose agents to other programs (<c>Lari:AgentProtocols</c>). Both are off unless the
/// host switches them on.
/// </summary>
internal sealed record AgentProtocolOptions(
    bool McpEnabled,
    bool A2AEnabled,
    IReadOnlyList<string> AllowedOrigins,
    string? PublicBaseUrl,
    TimeSpan Wait,
    TimeSpan StreamLimit,
    IReadOnlyList<string> Agents)
{
    public const string SectionName = "Lari:AgentProtocols";

    public const int DefaultWaitSeconds = 60;

    public const int MaxWaitSeconds = 600;

    public const int DefaultStreamSeconds = 300;

    public const int MaxStreamSeconds = 3_600;

    public static AgentProtocolOptions From(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var seconds = int.TryParse(section["WaitSeconds"], out var parsed)
            ? Math.Clamp(parsed, 0, MaxWaitSeconds)
            : DefaultWaitSeconds;
        var streamSeconds = int.TryParse(section["StreamSeconds"], out var limit)
            ? Math.Clamp(limit, 1, MaxStreamSeconds)
            : DefaultStreamSeconds;
        var origins = section.GetSection("AllowedOrigins").GetChildren()
            .Select(child => child.Value?.Trim().TrimEnd('/'))
            .Where(value => !string.IsNullOrEmpty(value))
            .Select(value => value!)
            .ToArray();
        var publicBaseUrl = section["PublicBaseUrl"]?.Trim().TrimEnd('/');
        return new AgentProtocolOptions(
            IsTrue(section["Mcp:Enabled"]),
            IsTrue(section["A2A:Enabled"]),
            origins,
            string.IsNullOrEmpty(publicBaseUrl) ? null : publicBaseUrl,
            TimeSpan.FromSeconds(seconds),
            TimeSpan.FromSeconds(streamSeconds),
            section.GetSection("Agents").GetChildren()
                .Select(child => child.Value?.Trim())
                .Where(value => !string.IsNullOrEmpty(value))
                .Select(value => value!)
                .ToArray());
    }

    /// <summary>Whether the operator listed the agent (by id, by name, or <c>*</c>). An empty list exposes nothing.</summary>
    public bool Exposes(Guid agentId, string name)
        => Agents.Any(listed => listed == "*"
            || string.Equals(listed, name, StringComparison.OrdinalIgnoreCase)
            || (Guid.TryParse(listed, out var id) && id == agentId));

    /// <summary>
    /// A request without an <c>Origin</c> header is not from a web page and passes. A web page is refused unless the operator listed its
    /// origin: the request's own host is not trusted, because a DNS rebinding page shares it.
    /// </summary>
    public bool AllowsOrigin(string? origin)
        => string.IsNullOrEmpty(origin)
            || AllowedOrigins.Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase);

    private static bool IsTrue(string? value) => bool.TryParse(value, out var enabled) && enabled;
}

using Lari.AI.Core.Integrations.OAuth;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Builders of OAuth connection and attempt records shared by the MongoDB and PostgreSQL MCP OAuth store tests.</summary>
internal static class McpOAuthStoreTestData
{
    public static McpOAuthConnection Connection(string tenant, Guid serverId, DateTimeOffset now)
        => new(tenant, serverId, tenant, Guid.NewGuid(), McpOAuthConnectionStatus.Connected, now)
        {
            Issuer = "https://auth.example.test",
            ResourceUri = "https://mcp.example.test/mcp",
            TokenEndpoint = "https://auth.example.test/token",
            ClientId = "client-1",
            Registration = McpOAuthClientRegistration.Dynamic,
            GrantedScopes = ["a", "b"],
            HasRefreshToken = true,
            AccessTokenExpiresAt = now.AddHours(1),
            ConnectedAt = now,
            ConnectedBy = "admin-1",
            TokenSecretKey = "mcp-oauth/key"
        };

    public static McpOAuthAttempt Attempt(string tenant, Guid serverId, string stateHash, DateTimeOffset expiresAt)
        => new(
            stateHash,
            tenant,
            serverId,
            "user-1",
            "cipher",
            "iv",
            "https://console.example.test/oauth/mcp/callback",
            "https://auth.example.test",
            "https://auth.example.test/token",
            "https://mcp.example.test/mcp",
            "client-1",
            McpOAuthClientRegistration.PreRegistered,
            expiresAt.AddMinutes(-10),
            expiresAt)
        {
            AttemptId = Guid.NewGuid(),
            Scopes = ["a"]
        };
}

using Npgsql;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The PostgreSQL policy, catalog, governance and login-counter stores use fixed table names, so every test class that
/// touches them belongs to the <c>PostgreSQL policy tables</c> collection (run
/// one at a time) and drops the tables when it is done.
/// </summary>
internal static class PostgresStoreTables
{
    public const string CollectionName = "PostgreSQL policy tables";

    public static async Task DropAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            DROP TABLE IF EXISTS lari_memory_policy_templates;
            DROP TABLE IF EXISTS lari_memory_ranking_policies;
            DROP TABLE IF EXISTS lari_rag_policies;
            DROP TABLE IF EXISTS lari_rag_documents;
            DROP TABLE IF EXISTS lari_rag_collections;
            DROP TABLE IF EXISTS lari_rag_cleanup_tasks;
            DROP TABLE IF EXISTS lari_mcp_server_tools;
            DROP TABLE IF EXISTS lari_mcp_servers;
            DROP TABLE IF EXISTS lari_api_tools;
            DROP TABLE IF EXISTS lari_memory_governance_policies;
            DROP TABLE IF EXISTS lari_memory_audit_log;
            DROP TABLE IF EXISTS lari_memory_graph_jobs;
            DROP TABLE IF EXISTS lari_memory_vector_jobs;
            DROP TABLE IF EXISTS lari_memory_embedding_states;
            DROP TABLE IF EXISTS lari_login_attempts;
            DROP TABLE IF EXISTS lari_generation_jobs;
            DROP TABLE IF EXISTS lari_scheduled_trigger_runs;
            DROP TABLE IF EXISTS lari_user_preferences;
            DROP TABLE IF EXISTS lari_access_profiles;
            DROP TABLE IF EXISTS lari_mcp_oauth_attempts;
            DROP TABLE IF EXISTS lari_mcp_oauth_registrations;
            DROP TABLE IF EXISTS lari_mcp_oauth_connections;
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }
}

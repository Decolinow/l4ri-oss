namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// One xUnit collection for every test class that creates, fills or drops the usage ledger tables
/// (<c>lari_embedding_usage</c>, <c>lari_generation_usage</c>) or the chat tables (<c>lari_chat_sessions</c>,
/// <c>lari_chat_messages</c>). The classes share one PostgreSQL database and some of them drop these tables when they are done,
/// and the usage paging tests use both families, so the classes run one at a time: separate collections let a drop in one
/// collection remove a table another one was just using.
/// </summary>
internal static class PostgresUsageAndChatTables
{
    public const string CollectionName = "PostgreSQL usage and chat tables";
}

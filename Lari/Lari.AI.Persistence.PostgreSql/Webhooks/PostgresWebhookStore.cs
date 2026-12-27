using Lari.AI.Core.Webhooks;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Webhooks;

/// <summary>
/// PostgreSQL <see cref="IWebhookStore"/> over <c>lari_webhook_subscriptions</c> and <c>lari_webhook_deliveries</c>. Records are JSONB
/// documents under the columns the queries use; the lease column of a delivery is authoritative and overlaid on the document when it is
/// read. Every read filters by tenant. <see cref="ClaimDueAsync"/> is one <c>UPDATE ... RETURNING</c> over rows locked with
/// <c>FOR UPDATE SKIP LOCKED</c>, so replicas never send the same delivery at the same time.
/// </summary>
public sealed class PostgresWebhookStore : PostgresStoreBase, IWebhookStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_webhook_subscriptions (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_webhook_subscriptions_tenant ON lari_webhook_subscriptions (tenant_id, created_at);
        CREATE TABLE IF NOT EXISTS lari_webhook_deliveries (
            id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            subscription_id UUID NOT NULL,
            status INT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            next_attempt_at TIMESTAMPTZ NOT NULL,
            leased_until TIMESTAMPTZ NULL,
            data JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_webhook_deliveries_due ON lari_webhook_deliveries (status, next_attempt_at);
        CREATE INDEX IF NOT EXISTS ix_lari_webhook_deliveries_tenant ON lari_webhook_deliveries (tenant_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_webhook_deliveries_subscription ON lari_webhook_deliveries (subscription_id);
        """;

    private const string DeliveryColumns = "data, leased_until";

    /// <summary>Creates the store over the given data source; the two webhook tables are created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresWebhookStore(NpgsqlDataSource dataSource) : base(dataSource, CreateTableSql) { }

    /// <inheritdoc />
    /// <remarks>A subscription id belongs to one tenant: an upsert whose id exists under another tenant changes nothing.</remarks>
    public async ValueTask UpsertSubscriptionAsync(WebhookSubscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var value = subscription with { TenantId = Normalize(subscription.TenantId) };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_webhook_subscriptions (id, tenant_id, created_at, data) VALUES (@id, @tenant, @created, @data)
            ON CONFLICT (id) DO UPDATE SET data = EXCLUDED.data, created_at = EXCLUDED.created_at
            WHERE lari_webhook_subscriptions.tenant_id = EXCLUDED.tenant_id
            """,
            connection);
        command.Parameters.AddWithValue("id", value.Id);
        command.Parameters.AddWithValue("tenant", value.TenantId);
        command.Parameters.Add(PostgresSql.Timestamp("created", value.CreatedAt));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(value)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WebhookSubscription?> GetSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT data FROM lari_webhook_subscriptions WHERE tenant_id = @tenant AND id = @id", connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Deserialize<WebhookSubscription>(reader.GetString(0)) : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_webhook_subscriptions WHERE tenant_id = @tenant ORDER BY created_at, id", connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        var result = new List<WebhookSubscription>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(Deserialize<WebhookSubscription>(reader.GetString(0)));
        return result;
    }

    /// <inheritdoc />
    /// <remarks>Deletes the subscription and its deliveries in one transaction.</remarks>
    public async ValueTask<bool> DeleteSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        int deleted;
        await using (var command = new NpgsqlCommand("DELETE FROM lari_webhook_subscriptions WHERE tenant_id = @tenant AND id = @id", connection, transaction))
        {
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("id", id);
            deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (deleted > 0)
        {
            await using var cascade = new NpgsqlCommand("DELETE FROM lari_webhook_deliveries WHERE tenant_id = @tenant AND subscription_id = @id", connection, transaction);
            cascade.Parameters.AddWithValue("tenant", tenant);
            cascade.Parameters.AddWithValue("id", id);
            await cascade.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return deleted > 0;
    }

    /// <inheritdoc />
    public async ValueTask AddDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var value = delivery with { TenantId = Normalize(delivery.TenantId) };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_webhook_deliveries (id, tenant_id, subscription_id, status, created_at, next_attempt_at, leased_until, data)
            VALUES (@id, @tenant, @subscription, @status, @created, @next, @leased, @data)
            """,
            connection);
        Bind(command, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>No upsert: a delivery deleted with its subscription while an attempt was running is not brought back.</remarks>
    public async ValueTask UpdateDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var value = delivery with { TenantId = Normalize(delivery.TenantId) };
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_webhook_deliveries
            SET status = @status, next_attempt_at = @next, leased_until = @leased, data = @data
            WHERE id = @id AND tenant_id = @tenant
            """,
            connection);
        Bind(command, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WebhookDelivery?> GetDeliveryAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {DeliveryColumns} FROM lari_webhook_deliveries WHERE tenant_id = @tenant AND id = @id", connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDelivery(reader) : null;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(
        string tenantId, Guid? subscriptionId, WebhookDeliveryStatus? status, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {DeliveryColumns} FROM lari_webhook_deliveries
            WHERE tenant_id = @tenant AND (@subscription::uuid IS NULL OR subscription_id = @subscription::uuid)
              AND (@status::int IS NULL OR status = @status::int)
            ORDER BY created_at DESC, id LIMIT @limit
            """,
            connection);
        command.Parameters.AddWithValue("tenant", Normalize(tenantId));
        command.Parameters.AddWithValue("subscription", subscriptionId is { } s ? s : DBNull.Value);
        command.Parameters.AddWithValue("status", status is { } w ? (int)w : DBNull.Value);
        command.Parameters.AddWithValue("limit", Math.Max(1, limit));
        var result = new List<WebhookDelivery>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadDelivery(reader));
        return result;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookDelivery>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int batchSize, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_webhook_deliveries SET leased_until = @lease
            WHERE id IN (
                SELECT id FROM lari_webhook_deliveries
                WHERE status = 0 AND next_attempt_at <= @now AND (leased_until IS NULL OR leased_until <= @now)
                ORDER BY next_attempt_at, id LIMIT @batch FOR UPDATE SKIP LOCKED)
            RETURNING data, leased_until, next_attempt_at
            """,
            connection);
        command.Parameters.Add(PostgresSql.Timestamp("lease", leaseUntil));
        command.Parameters.Add(PostgresSql.Timestamp("now", now));
        command.Parameters.AddWithValue("batch", Math.Max(1, batchSize));
        var claimed = new List<(DateTimeOffset Due, WebhookDelivery Delivery)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            claimed.Add((PostgresSql.ReadTimestamp(reader, 2), ReadDelivery(reader)));
        }

        return claimed.OrderBy(item => item.Due).Select(item => item.Delivery).ToList();
    }

    private static void Bind(NpgsqlCommand command, WebhookDelivery value)
    {
        command.Parameters.AddWithValue("id", value.Id);
        command.Parameters.AddWithValue("tenant", value.TenantId);
        command.Parameters.AddWithValue("subscription", value.SubscriptionId);
        command.Parameters.AddWithValue("status", (int)value.Status);
        command.Parameters.Add(PostgresSql.Timestamp("created", value.CreatedAt));
        command.Parameters.Add(PostgresSql.Timestamp("next", value.NextAttemptAt));
        command.Parameters.Add(PostgresSql.Timestamp("leased", value.LeasedUntil));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(value)));
    }

    private static WebhookDelivery ReadDelivery(NpgsqlDataReader reader)
        => Deserialize<WebhookDelivery>(reader.GetString(0)) with { LeasedUntil = PostgresSql.ReadNullableTimestamp(reader, 1) };

    private static string Normalize(string tenantId) => (tenantId ?? string.Empty).Trim().ToLowerInvariant();
}

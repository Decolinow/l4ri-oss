using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Billing;

/// <summary>
/// Durable <see cref="IBudgetReservationStore"/> in <c>lari_budget_holds</c>. <see cref="TryHoldAsync"/> is one transaction that starts with a
/// transaction-scoped advisory lock on the tenant (<c>pg_advisory_xact_lock(hashtextextended(tenant, 1))</c>), deletes the tenant's expired rows,
/// sums the live holds that count toward each constraint (a hold counts toward a budget that is as wide as or wider than the hold), decides with
/// <see cref="BudgetHoldEvaluator.Decide"/> and inserts the hold when every constraint passes. Two replicas therefore cannot both pass a limit.
/// </summary>
public sealed class PostgresBudgetReservationStore : PostgresStoreBase, IBudgetReservationStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_budget_holds (
            hold_id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            user_id TEXT NULL,
            agent_id TEXT NULL,
            unit INT NOT NULL,
            currency TEXT NOT NULL,
            amount NUMERIC(38, 10) NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_lari_budget_holds_tenant ON lari_budget_holds (tenant_id, unit, currency, expires_at);
        """;

    private const string SumSql = """
        SELECT coalesce(sum(amount), 0) FROM lari_budget_holds
        WHERE tenant_id = @t AND unit = @u AND currency = @c AND expires_at > @now
          AND (@cuser::text IS NULL OR user_id = @cuser)
          AND (@cagent::text IS NULL OR agent_id = @cagent)
        """;

    private readonly TimeProvider _clock;
    private readonly int _maxPerTenant;

    /// <summary>Creates the store over the given data source; the <c>lari_budget_holds</c> table is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    /// <param name="settings">Limits of the store; <see cref="BudgetHoldStoreSettings.Default"/> when <c>null</c>. Only <c>MaxPerTenant</c> (live holds allowed per tenant) is used.</param>
    /// <param name="clock">Time source for expiry decisions; <see cref="TimeProvider.System"/> when <c>null</c>.</param>
    public PostgresBudgetReservationStore(NpgsqlDataSource dataSource, BudgetHoldStoreSettings? settings = null, TimeProvider? clock = null)
        : base(dataSource, CreateTableSql)
    {
        _clock = clock ?? TimeProvider.System;
        _maxPerTenant = (settings ?? BudgetHoldStoreSettings.Default).MaxPerTenant;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The check and the insert run in one transaction under a per-tenant advisory lock. A rejected hold is rolled back and returned as is.
    /// When the tenant already has <c>MaxPerTenant</c> hold rows the call fails instead of inserting; the amount stored is the amount the evaluator granted.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="hold"/> or <paramref name="constraints"/> is <c>null</c>.</exception>
    /// <exception cref="LariException">The tenant already holds the maximum number of holds (category <see cref="LariErrorCategory.BudgetExceeded"/>).</exception>
    public async ValueTask<BudgetHoldResult> TryHoldAsync(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hold);
        ArgumentNullException.ThrowIfNull(constraints);
        var currency = BudgetHoldEvaluator.NormalizeCurrency(hold.Unit, hold.Currency);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();

        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@t, 1))", connection, transaction))
        {
            gate.Parameters.AddWithValue("t", hold.TenantId);
            await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var purge = new NpgsqlCommand("DELETE FROM lari_budget_holds WHERE tenant_id = @t AND expires_at <= @now", connection, transaction))
        {
            purge.Parameters.AddWithValue("t", hold.TenantId);
            purge.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now.UtcDateTime);
            await purge.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var helds = new decimal[constraints.Count];
        for (var index = 0; index < constraints.Count; index++)
        {
            helds[index] = await SumAsync(
                connection, transaction, hold.TenantId, constraints[index].UserId, constraints[index].AgentId, hold.Unit, currency, now, cancellationToken)
                .ConfigureAwait(false);
        }

        var result = BudgetHoldEvaluator.Decide(hold.Amount, helds, constraints, mode, minimum);
        if (!result.Accepted)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return result;
        }

        await using (var count = new NpgsqlCommand("SELECT count(*) FROM lari_budget_holds WHERE tenant_id = @t", connection, transaction))
        {
            count.Parameters.AddWithValue("t", hold.TenantId);
            if (Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) >= _maxPerTenant)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw new LariException(
                    LariErrorCategory.BudgetExceeded,
                    $"Too many model calls are in flight for this tenant ({_maxPerTenant} holds); the call is not sent. Try again when running calls finish.");
            }
        }

        await using (var insert = new NpgsqlCommand(
            "INSERT INTO lari_budget_holds (hold_id, tenant_id, user_id, agent_id, unit, currency, amount, expires_at) "
            + "VALUES (@id, @t, @user, @agent, @unit, @currency, @amount, @expires)",
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("id", hold.Id);
            insert.Parameters.AddWithValue("t", hold.TenantId);
            insert.Parameters.Add(new NpgsqlParameter("user", NpgsqlDbType.Text) { Value = (object?)hold.UserId ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Text) { Value = (object?)hold.AgentId ?? DBNull.Value });
            insert.Parameters.AddWithValue("unit", (int)hold.Unit);
            insert.Parameters.AddWithValue("currency", currency);
            insert.Parameters.AddWithValue("amount", NpgsqlDbType.Numeric, result.Granted);
            insert.Parameters.AddWithValue("expires", NpgsqlDbType.TimestampTz, hold.ExpiresAt.UtcDateTime);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    /// <remarks>Deletes the hold by tenant and id; releasing an unknown or already expired hold does nothing.</remarks>
    public async ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("DELETE FROM lari_budget_holds WHERE tenant_id = @t AND hold_id = @id", connection);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("id", holdId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Only moves the expiry later: a hold whose current expiry is not earlier than <paramref name="expiresAt"/> is left unchanged.</remarks>
    public async ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "UPDATE lari_budget_holds SET expires_at = @expires WHERE tenant_id = @t AND hold_id = @id AND expires_at < @expires", connection);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("id", holdId);
        command.Parameters.AddWithValue("expires", NpgsqlDbType.TimestampTz, expiresAt.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Sums unexpired holds of the tenant in the given unit and (normalized) currency; a null <paramref name="userId"/> or <paramref name="agentId"/> does not narrow the sum.</remarks>
    public async ValueTask<decimal> SumLiveAsync(
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await SumAsync(
            connection, null, tenantId, userId, agentId, unit, BudgetHoldEvaluator.NormalizeCurrency(unit, currency), now, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Holds of the tenant whose expiry is after <paramref name="now"/>; the order is not specified.</remarks>
    public async ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT hold_id, user_id, agent_id, unit, currency, amount, expires_at FROM lari_budget_holds WHERE tenant_id = @t AND expires_at > @now",
            connection);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now.UtcDateTime);
        var holds = new List<BudgetHold>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            holds.Add(new BudgetHold(
                reader.GetGuid(0),
                tenantId,
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                (BudgetHoldUnit)reader.GetInt32(3),
                reader.GetString(4),
                reader.GetDecimal(5),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc))));
        }

        return holds;
    }

    private static async Task<decimal> SumAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SumSql, connection, transaction);
        command.Parameters.AddWithValue("t", tenantId);
        command.Parameters.AddWithValue("u", (int)unit);
        command.Parameters.AddWithValue("c", currency);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now.UtcDateTime);
        command.Parameters.Add(new NpgsqlParameter("cuser", NpgsqlDbType.Text) { Value = (object?)userId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("cagent", NpgsqlDbType.Text) { Value = (object?)agentId ?? DBNull.Value });
        return Convert.ToDecimal(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0m);
    }
}

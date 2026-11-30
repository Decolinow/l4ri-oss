using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Identity;

/// <summary>Finds memberships and settings written before access profiles (see <see cref="LegacyAccessDataFindings"/>). The tables may not exist yet on a fresh database.</summary>
internal sealed class PostgresLegacyAccessDataProbe(NpgsqlDataSource dataSource) : ILegacyAccessDataProbe
{
    public async ValueTask<LegacyAccessDataFindings> FindAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var memberships = 0;
        if (await TableExistsAsync(connection, "lari_tenant_memberships", cancellationToken))
        {
            var sql = $"""
                SELECT ({Array("Roles")})::text, ({Array("Permissions")})::text
                FROM lari_tenant_memberships
                WHERE jsonb_array_length({Array("ProfileIds")}) = 0
                  AND (jsonb_array_length({Array("Roles")}) > 0 OR jsonb_array_length({Array("Permissions")}) > 0)
                LIMIT 10000
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (Texts(reader.GetString(0)).Any()
                    || Texts(reader.GetString(1)).Any(permission => !LariPermissions.HostLevel.Contains(permission, StringComparer.OrdinalIgnoreCase)))
                {
                    memberships++;
                }
            }
        }

        var settings = 0;
        if (await TableExistsAsync(connection, "lari_system_settings", cancellationToken))
        {
            var sql = $"""
                SELECT COUNT(*)
                FROM lari_system_settings
                WHERE jsonb_array_length({Array("DefaultProfileIds")}) = 0
                  AND (jsonb_array_length({Array("DefaultRoles")}) > 0 OR jsonb_array_length({Array("DefaultPermissions")}) > 0)
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            settings = (int)Math.Min(Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture), int.MaxValue);
        }

        return new LegacyAccessDataFindings(memberships, settings);
    }

    // The JSON array at the property, or an empty one when the property is absent, null or not an array.
    private static string Array(string property)
        => $"CASE WHEN jsonb_typeof(data->'{property}') = 'array' THEN data->'{property}' ELSE '[]'::jsonb END";

    private static async Task<bool> TableExistsAsync(NpgsqlConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection)
        {
            Parameters = { new() { Value = table } }
        };
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static string[] Texts(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                .Select(item => item.GetString()!)
                .ToArray()
            : [];
    }
}

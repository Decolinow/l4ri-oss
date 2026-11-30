using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.DependencyInjection;
using Lari.AI.Persistence.PostgreSql.Modules;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Service-collection checks for <c>AddLariPostgresStoragePreferenceStore()</c>; no database is contacted.</summary>
public sealed class PostgresStoragePreferenceRegistrationTests
{
    [Fact]
    public void AddLariPostgresStoragePreferenceStore_WinsOverAddLariStorageInEitherOrder()
    {
        foreach (var durableFirst in new[] { true, false })
        {
            var services = new ServiceCollection();
            services.AddSingleton(NpgsqlDataSource.Create(
                "Host=127.0.0.1;Port=1;Username=u;Password=p;Database=registration_only"));
            if (durableFirst)
            {
                services.AddLariPostgresStoragePreferenceStore();
                services.AddLariStorage();
            }
            else
            {
                services.AddLariStorage();
                services.AddLariPostgresStoragePreferenceStore();
            }

            using var provider = services.BuildServiceProvider();

            Assert.IsType<PostgresStoragePreferenceStore>(
                provider.GetRequiredService<IStoragePreferenceStore>());
        }
    }
}

using Neo4j.Driver;

namespace Lari.AI.Hosting.Status;

/// <summary>Probe of the host-default Neo4j: <c>RETURN 1</c> with a short timeout, and the server version from the components list.</summary>
internal sealed class Neo4jStatusHealthCheck(Func<CancellationToken, Task<string?>> query, TimeSpan? timeout = null)
    : StatusProbeCheck("Neo4j", timeout ?? DefaultTimeout)
{
    protected override async Task<string?> ProbeAsync(CancellationToken cancellationToken)
    {
        var reported = await query(cancellationToken);
        if (string.IsNullOrWhiteSpace(reported))
        {
            return null;
        }

        return reported.StartsWith('v') ? reported : "v" + reported;
    }

    internal static Neo4jStatusHealthCheck FromDriver(Func<IDriver> driver)
        => new(async cancellationToken =>
        {
            await using var session = driver().AsyncSession();
            await session.ExecuteReadAsync(async tx =>
            {
                var cursor = await tx.RunAsync("RETURN 1 AS ok");
                await cursor.ConsumeAsync();
                return true;
            }, config => config.WithTimeout(DefaultTimeout)).WaitAsync(cancellationToken);

            try
            {
                return await session.ExecuteReadAsync(async tx =>
                {
                    var cursor = await tx.RunAsync(
                        "CALL dbms.components() YIELD name, versions WHERE name = 'Neo4j Kernel' RETURN versions[0] AS version");
                    var records = await cursor.ToListAsync();
                    return records.Count == 0 ? null : records[0]["version"].As<string?>();
                }, config => config.WithTimeout(DefaultTimeout)).WaitAsync(cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The version is a nicety: a server that answered RETURN 1 is reachable.
                return null;
            }
        });
}

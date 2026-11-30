using Lari.AI.Core.Observability.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// Logs one Warning at startup when no <c>Lari:Observability:UserHashKey</c> is configured: log lines then carry no <c>user_hash</c>
/// (the field is omitted, never replaced by a weaker hash).
/// </summary>
public sealed partial class UserHashKeyStartupCheck(ILogger<UserHashKeyStartupCheck> logger) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!UserHash.HasKey)
        {
            LogMissingKey(logger);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lari:Observability:UserHashKey is not set: log lines carry no user_hash")]
    private static partial void LogMissingKey(ILogger logger);
}

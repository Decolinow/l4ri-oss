using System.Security.Cryptography;
using Lari.Samples.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.MultiTenantHost.Client;

/// <summary>
/// Entry point of the client. By default it starts the sample host in this process on a loopback port chosen at start-up
/// (with a random encryption key that is never printed) and drives it. With <c>--base-url</c> it drives a host that is
/// already running (<c>dotnet run --project Lari/Lari.Samples.MultiTenantHost</c> with <c>LARI_ENCRYPTION_KEY</c> set).
/// </summary>
public static class MultiTenantClientApp
{
    /// <summary>Runs the client. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken ct)
    {
        var console = new SampleConsole(args, output);
        console.Banner("Multi-tenant host and administration", mode);
        if (mode.IsReal)
        {
            console.Line("Nothing in this example calls a paid or external service, so real mode runs the same offline scenario.");
        }

        var baseUrl = ArgumentValue(args, "--base-url");
        if (baseUrl is not null)
        {
            console.Line($"Driving the host at {baseUrl} (it must be a host composed like Lari.Samples.MultiTenantHost, and fresh: bootstrap runs once).");
            await MultiTenantScenario.RunAsync(() => new HttpClient { BaseAddress = new Uri(baseUrl) }, console, ct);
            console.WriteResults();
            return 0;
        }

        var app = MultiTenantSampleHost.Build(
            [],
            builder =>
            {
                // Offline means nothing from the environment: only these values configure the host.
                builder.Configuration.Sources.Clear();
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [MultiTenantSampleHost.EncryptionKeyName] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                });
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Logging.SetMinimumLevel(LogLevel.Error);
            });
        await MultiTenantSampleHost.InitializeAsync(app, ct);
        await app.StartAsync(ct);
        try
        {
            var address = new Uri(app.Urls.First());
            await MultiTenantScenario.RunAsync(() => new HttpClient { BaseAddress = address }, console, ct);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }

        console.WriteResults();
        return 0;
    }

    private static string? ArgumentValue(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}

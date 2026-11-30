using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.CliWorkspace;

/// <summary>
/// The model provider of the example: a loopback server that answers the Anthropic Messages route with a fixed usage
/// (300 input and 100 output tokens per call) and records each request. The metering gateway forwards to it with the
/// real key, so a request that carries the real key proves the substitution worked; the fake CLI never holds that key.
/// </summary>
public sealed class ScriptedUpstream : IAsyncDisposable
{
    /// <summary>Input tokens the upstream reports per call.</summary>
    public const int InputTokensPerCall = 300;

    /// <summary>Output tokens the upstream reports per call.</summary>
    public const int OutputTokensPerCall = 100;

    private readonly WebApplication _app;
    private readonly object _gate = new();
    private readonly List<bool> _usedRealKey = [];

    private ScriptedUpstream(WebApplication app, string baseAddress, string realKey)
    {
        _app = app;
        BaseAddress = baseAddress;
        RealKey = realKey;
    }

    /// <summary>The loopback address (no path) the connection's <c>BaseUrl</c> points at.</summary>
    public string BaseAddress { get; }

    /// <summary>The throwaway provider key this upstream expects, generated at start-up. It is never printed.</summary>
    public string RealKey { get; }

    /// <summary>How many model calls reached the upstream.</summary>
    public int RequestCount
    {
        get
        {
            lock (_gate)
            {
                return _usedRealKey.Count;
            }
        }
    }

    /// <summary>True when every request carried the real key in <c>x-api-key</c> (and so was not made with a gateway token).</summary>
    public bool EveryRequestUsedTheRealKey
    {
        get
        {
            lock (_gate)
            {
                return _usedRealKey.All(used => used);
            }
        }
    }

    /// <summary>Starts the upstream on an ephemeral loopback port.</summary>
    public static async Task<ScriptedUpstream> StartAsync()
    {
        var realKey = "sample-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        ScriptedUpstream? self = null;
        app.MapPost("/v1/messages", (HttpContext context) =>
        {
            var used = context.Request.Headers["x-api-key"].ToString() == realKey;
            lock (self!._gate)
            {
                self._usedRealKey.Add(used);
            }

            return Results.Text(
                $"{{\"type\":\"message\",\"usage\":{{\"input_tokens\":{InputTokensPerCall},\"output_tokens\":{OutputTokensPerCall}}}}}",
                "application/json",
                statusCode: 200);
        });
        await app.StartAsync().ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new ScriptedUpstream(app, address.TrimEnd('/'), realKey);
        return self;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}

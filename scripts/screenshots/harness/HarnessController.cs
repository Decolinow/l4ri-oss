#pragma warning disable CS1591 // a capture-only controller: no XML documentation (the API project fails the build on a missing one)
using System.Net;
using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

[assembly: HostingStartup(typeof(Lari.AI.Api.LocalEcho.HarnessStartup))]

namespace Lari.AI.Api.LocalEcho;

/// <summary>
/// Replaces the outbound HTTP client of API tools with the stub handler, so Program.cs stays untouched. It runs when the process starts with
/// <c>ASPNETCORE_HOSTINGSTARTUPASSEMBLIES=Lari.AI.Api</c>. The framework registers its own client with <c>TryAdd</c>, so this registration wins whether the
/// startup assembly runs before or after it.
/// </summary>
public sealed class HarnessStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder)
        => builder.ConfigureServices(services =>
        {
            services.AddSingleton(
                Lari.AI.Runtime.Security.OutboundHttpClients.FromUnguarded(new HttpClient(new HarnessStubHandler(), disposeHandler: false)));
            Console.Error.WriteLine("harness: the outbound HTTP client of API tools is the stub handler");
        });
}

public sealed class HarnessStubHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "/";
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var json = path.StartsWith("/orders/", StringComparison.Ordinal)
            ? "{\"orderId\":\"" + path[8..] + "\",\"status\":\"shipped\",\"carrier\":\"Postal service\",\"trackingNumber\":\"1Z-NW-884901\",\"estimatedDelivery\":\"2026-11-28\",\"items\":[{\"sku\":\"BOOT-RIDGE-44\",\"quantity\":1}]}"
            : path.StartsWith("/refunds", StringComparison.Ordinal)
                ? "{\"status\":\"accepted\",\"refundId\":\"RF-20931\",\"payout\":\"original payment method\"}"
                : "{\"status\":\"queued\",\"messageId\":\"SN-55102\"}";
        _ = body;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

public sealed record HarnessMemory(string UserId, string Content, string SessionId, string RunId, string Category, int Importance, string? AgentId);
public sealed record HarnessMemories(string TenantId, List<HarnessMemory> Items);
public sealed record HarnessGeneration(string UserId, string? AgentId, string ModelId, string Operation, string Provider, decimal Units, decimal UnitCost, string Currency, DateTimeOffset Timestamp);
public sealed record HarnessGenerations(string TenantId, List<HarnessGeneration> Rows);
public sealed record HarnessEntity(string Name, string Type);
public sealed record HarnessChunk(string Content, string? SectionPath, List<HarnessEntity> Entities);
public sealed record HarnessGraphDocument(string TenantId, Guid? CollectionId, string Title, string FileName, List<HarnessChunk> Chunks);

[ApiController]
[AllowAnonymous]
[Route("harness")]
public sealed class HarnessController(IMemoryAuditStore audit, IEnumerable<IGraphDocumentStore> graphStores, IGenerationUsageStore usage) : ControllerBase
{
    [HttpPost("memories")]
    public async Task<IActionResult> Memories([FromBody] HarnessMemories body, CancellationToken ct)
    {
        var offset = 0;
        foreach (var item in body.Items)
        {
            var when = DateTimeOffset.UtcNow.AddDays(-(body.Items.Count - offset)).AddMinutes(offset * 7);
            offset++;
            await audit.RecordAsync(new MemoryAuditEntry(Guid.NewGuid(), body.TenantId, item.UserId, MemoryAuditAction.Write, item.Content, when)
            {
                MemoryId = Guid.NewGuid().ToString("N"), SessionId = item.SessionId, RunId = item.RunId,
                AgentId = item.AgentId is null ? null : new AgentId(Guid.Parse(item.AgentId)),
            }, ct);
        }

        return Ok(new { saved = body.Items.Count });
    }

    [HttpPost("generation")]
    public async Task<IActionResult> Generation([FromBody] HarnessGenerations body, CancellationToken ct)
    {
        foreach (var row in body.Rows)
        {
            await usage.RecordAsync(new GenerationUsageRecord(
                Guid.NewGuid(), body.TenantId,
                new GenerationUsageLineItem(row.Operation, row.Provider, row.Units, row.UnitCost, Math.Round(row.Units * row.UnitCost, 4), row.Currency),
                row.UserId, null, row.Timestamp, row.AgentId, row.ModelId), ct);
        }

        return Ok(new { saved = body.Rows.Count });
    }

    [HttpPost("graph")]
    public async Task<IActionResult> Graph([FromBody] HarnessGraphDocument body, CancellationToken ct)
    {
        var store = graphStores.OfType<Lari.AI.Runtime.Retrieval.Application.InMemoryGraphDocumentStore>().First();
        var index = 0;
        var chunks = body.Chunks.Select(c => new GraphChunk(
            $"{body.FileName}-{index}", index++, c.Content, c.SectionPath, "paragraph",
            c.Entities.Select(e => new GraphEntity(
                $"{e.Type}:{e.Name.ToLowerInvariant()}", e.Name, e.Type, e.Name.ToLowerInvariant())).ToList())).ToList();
        await store.IndexDocumentAsync(new GraphDocument(Guid.NewGuid(), body.TenantId, body.Title, body.FileName, chunks) { CollectionId = body.CollectionId }, ct);
        return Ok(new { chunks = chunks.Count });
    }
}

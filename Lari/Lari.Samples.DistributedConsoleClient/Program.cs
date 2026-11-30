using System.Net;
using System.Net.Http.Json;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;

var tenantId = GetOptionValue(args, "--tenant")
    ?? Environment.GetEnvironmentVariable("LARI_TENANT_ID")
    ?? "tenant-a";
var baseUrl = GetOptionValue(args, "--base-url")
    ?? Environment.GetEnvironmentVariable("LARI_CONTROL_PLANE_URL")
    ?? "http://localhost:15080";
var collectionName = GetOptionValue(args, "--collection")
    ?? Environment.GetEnvironmentVariable("LARI_COLLECTION")
    ?? $"{tenantId}-docs";
var allowInsecure = args.Contains("--allow-insecure", StringComparer.OrdinalIgnoreCase);

Console.WriteLine($"LARI — Distributed Control Plane Client");
Console.WriteLine("=========================================");
Console.WriteLine($"Control plane : {baseUrl}");
Console.WriteLine($"Tenant        : {tenantId}");
Console.WriteLine($"Collection    : {collectionName}");
Console.WriteLine();

using var handler = new HttpClientHandler();
if (allowInsecure)
{
    handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
}

using var client = new HttpClient(handler)
{
    BaseAddress = new Uri(baseUrl),
    Timeout = TimeSpan.FromSeconds(60),
};

try
{
    await ShowTenantOverviewAsync(client, tenantId);

    var docs = new[]
    {
        new RagDocument(
            "lari-doc-1",
            "LARI is a modular AI application framework for .NET. Its runtime is distributed: control-plane orchestration, module-plane workers.",
            new Dictionary<string, object> { ["source"] = "smoke" }),
        new RagDocument(
            "lari-doc-2",
            "Retrieval workers hold their own connection to the shared query-serving vector index, never to a system-of-record store.",
            new Dictionary<string, object> { ["source"] = "smoke" }),
        new RagDocument(
            "lari-doc-3",
            "Memory governance policies decide whether a tenant's agent memory is retained and how long its results may be ranked.",
            new Dictionary<string, object> { ["source"] = "smoke" }),
    };

    await IngestAsync(client, tenantId, collectionName, docs);
    await SearchAsync(client, tenantId, collectionName, "How does a retrieval worker reach the vector index?");
    await RankAsync(client, tenantId);
}
catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
{
    return Fail($"The control plane is reachable but could not dispatch to a module-plane worker ({ex.StatusCode}). " +
        "Start the retrieval/memory workers and retry.");
}
catch (HttpRequestException ex) when (ex.InnerException is System.Net.Sockets.SocketException or HttpRequestException)
{
    return Fail($"Could not reach the control plane at {baseUrl}. Start Lari.Samples.ControlPlaneHost and retry.");
}

Console.WriteLine();
Console.WriteLine("Smoke run complete.");
return 0;

static async Task ShowTenantOverviewAsync(HttpClient client, string tenantId)
{
    Console.WriteLine("1) Runtime overview");
    Console.WriteLine("-------------------");
    var overview = await client.GetFromJsonAsync<TenantOverviewResponse>($"api/admin/runtime/overview/{tenantId}");
    if (overview is null)
    {
        return;
    }

    Console.WriteLine($"   Modules: {string.Join(", ", overview.Modules.Select(module => $"{module.ModuleName}:{(module.IsEnabled ? "on" : "off")}"))}");
    Console.WriteLine($"   RAG collections: {string.Join(", ", overview.RagCollections.Select(c => c.Name))}");
    Console.WriteLine($"   RAG policies: {string.Join(", ", overview.RagPolicies.Select(p => p.Name))}");
    Console.WriteLine($"   Memory governance: enabled={overview.MemoryEnabled}");
    Console.WriteLine();
}

static string? GetOptionValue(IReadOnlyList<string> arguments, string option)
{
    for (var index = 0; index < arguments.Count - 1; index++)
    {
        if (arguments[index].Equals(option, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[index + 1];
        }
    }

    return null;
}

static async Task IngestAsync(HttpClient client, string tenantId, string collectionName, IReadOnlyList<RagDocument> docs)
{
    Console.WriteLine("2) Ingest into the tenant's RAG collection");
    Console.WriteLine("-------------------------------------------");
    var response = await client.PostAsJsonAsync($"api/demo/retrieval/{tenantId}/ingest", new { CollectionName = collectionName, Documents = docs });
    await EnsureSuccessAsync(response, "ingest");
    Console.WriteLine($"   {docs.Count} document(s) ingested into '{collectionName}' via the module-plane worker.");
    Console.WriteLine();
}

static async Task SearchAsync(HttpClient client, string tenantId, string collectionName, string query)
{
    Console.WriteLine("3) Search");
    Console.WriteLine("---------");
    var response = await client.PostAsJsonAsync($"api/demo/retrieval/{tenantId}/search", new { CollectionName = collectionName, Query = query, Limit = 3 });
    await EnsureSuccessAsync(response, "search");
    var results = await response.Content.ReadFromJsonAsync<IReadOnlyList<RagQueryResult>>();
    if (results is null || results.Count == 0)
    {
        Console.WriteLine("   No results.");
    }
    else
    {
        foreach (var result in results)
        {
            Console.WriteLine($"   [{result.Score:0.000}] {result.Content}");
        }
    }

    Console.WriteLine();
}

static async Task RankAsync(HttpClient client, string tenantId)
{
    Console.WriteLine("4) Memory rank");
    Console.WriteLine("--------------");
    var now = DateTimeOffset.UtcNow;
    var synthetic = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
    {
        ["vector"] =
        [
            new MemorySearchResult("mem-1", "The user prefers short, direct answers.", 0.9, "session-1", "preference", 5, "high vector similarity", now),
            new MemorySearchResult("mem-2", "The user works on the LARI .NET framework.", 0.6, "session-1", "topic", 3, "medium vector similarity", now.AddDays(-2)),
        ],
        ["keyword"] =
        [
            new MemorySearchResult("mem-2", "The user works on the LARI .NET framework.", 0.8, "session-1", "topic", 3, "keyword overlap", now.AddDays(-2)),
            new MemorySearchResult("mem-3", "The user asked about distributed execution in week 32.", 0.4, "session-2", "topic", 2, "partial keyword overlap", now.AddDays(-5)),
        ],
    };
    var policy = MemoryRankingPolicy.CreateDefault(tenantId);

    var response = await client.PostAsJsonAsync($"api/demo/memory/{tenantId}/rank", new { ResultsByBackend = synthetic, Policy = policy });
    await EnsureSuccessAsync(response, "rank");
    var ranked = await response.Content.ReadFromJsonAsync<IReadOnlyList<MemorySearchResult>>();
    if (ranked is null || ranked.Count == 0)
    {
        Console.WriteLine("   No ranked results.");
    }
    else
    {
        foreach (var result in ranked)
        {
            Console.WriteLine($"   [{result.Score:0.000}] ({result.Category}, importance {result.Importance}) {result.Content}");
        }
    }

    Console.WriteLine();
}

static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation)
{
    if (response.IsSuccessStatusCode)
    {
        return;
    }

    var body = await response.Content.ReadAsStringAsync();
    throw new HttpRequestException(
        $"{operation} failed with {response.StatusCode}: {body}",
        inner: null,
        statusCode: response.StatusCode);
}

static int Fail(string message)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"Error: {message}");
    Console.ResetColor();
    return 1;
}

// Response DTOs mirroring Lari.Samples.ControlPlaneHost's RuntimeOverviewController.
internal sealed record TenantOverviewResponse(
    string TenantId,
    IReadOnlyList<ModuleEnablementResponse> Modules,
    IReadOnlyList<RagCollectionResponse> RagCollections,
    IReadOnlyList<RagPolicyResponse> RagPolicies,
    bool MemoryEnabled,
    TimeSpan? MemoryRetentionPeriod,
    DateTimeOffset MemoryUpdatedAt,
    string MemoryUpdatedBy);

internal sealed record ModuleEnablementResponse(string ModuleName, bool IsEnabled, DateTimeOffset UpdatedAt, string UpdatedBy);

internal sealed record RagCollectionResponse(string Name, string VectorStoreName, int EmbeddingDimensions, bool IsEnabled, bool QueryLogEnabled);

internal sealed record RagPolicyResponse(Guid Id, string Name, string FusionType, bool QueryLogEnabled, DateTimeOffset UpdatedAt);

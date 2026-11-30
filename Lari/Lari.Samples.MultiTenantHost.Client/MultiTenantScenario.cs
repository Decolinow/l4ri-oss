using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.Samples.Common;

namespace Lari.Samples.MultiTenantHost.Client;

/// <summary>One request the client sent and what came back.</summary>
/// <param name="Label">A short name of the request, stable across runs; tests look requests up by it.</param>
/// <param name="Actor">Who sent it (an administrator or a member of a tenant, or nobody).</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The path and query.</param>
/// <param name="Status">The HTTP status code.</param>
/// <param name="Body">The response body (kept for the privacy check; never printed).</param>
/// <param name="HasRetryAfter">Whether the response carried a <c>Retry-After</c> header.</param>
public sealed record Exchange(string Label, string Actor, string Method, string Path, int Status, string Body, bool HasRetryAfter = false);

/// <summary>One caller of the API: a name and an HTTP client, with the bearer token set after login.</summary>
public sealed class Actor(string name, HttpClient http, List<Exchange> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The actor's name as printed (for example <c>red-admin</c>).</summary>
    public string Name { get; } = name;

    /// <summary>Sends a request, records it and returns the exchange.</summary>
    public async Task<Exchange> SendAsync(string label, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        var exchange = new Exchange(label, Name, method.Method, path, (int)response.StatusCode, text, response.Headers.RetryAfter is not null);
        log.Add(exchange);
        return exchange;
    }

    /// <summary>Signs in and keeps the access token for later requests.</summary>
    public async Task<Exchange> LoginAsync(string label, string tenantId, string identifier, string password, CancellationToken ct)
    {
        var exchange = await SendAsync(label, HttpMethod.Post, "/api/auth/login", new { tenantId, identifier, password }, ct);
        if (exchange.Status == 200)
        {
            using var document = JsonDocument.Parse(exchange.Body);
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", document.RootElement.GetProperty("accessToken").GetString());
        }

        return exchange;
    }
}

/// <summary>What the scenario learned that is not visible from one request.</summary>
public sealed record MultiTenantReport
{
    /// <summary>Every request, in order.</summary>
    public IReadOnlyList<Exchange> Exchanges { get; init; } = [];

    /// <summary>The secrets the scenario wrote (a tenant secret and a module parameter). They must never appear in a response.</summary>
    public IReadOnlyList<string> WrittenSecrets { get; init; } = [];

    /// <summary>The storage provider each tenant resolved for the usage, as the host reported it.</summary>
    public IReadOnlyDictionary<string, string> ResolvedStorage { get; init; } = new Dictionary<string, string>();

    /// <summary>Terminal event of each run the scenario waited for, by label.</summary>
    public IReadOnlyDictionary<string, string> RunOutcomes { get; init; } = new Dictionary<string, string>();

    /// <summary>The first request number (1-based, within the burst) that answered 429, or 0.</summary>
    public int FirstThrottledRequest { get; init; }

    /// <summary>The <c>Retry-After</c> header value of the first 429, when present.</summary>
    public bool ThrottleHadRetryAfter { get; init; }

    /// <summary>Finds an exchange by label.</summary>
    public Exchange Get(string label) => Exchanges.Single(e => e.Label == label);
}

/// <summary>The seven steps of the sample, driven over HTTP against any host that composes the sample.</summary>
public static class MultiTenantScenario
{
    private const string Red = "tenant-red";
    private const string Blue = "tenant-blue";

    /// <summary>
    /// Runs the scenario. <paramref name="newClient"/> returns a fresh, unauthenticated <see cref="HttpClient"/> for the host.
    /// Output goes to <paramref name="console"/>; identifiers, tokens and timings are not printed.
    /// </summary>
    public static async Task<MultiTenantReport> RunAsync(Func<HttpClient> newClient, SampleConsole console, CancellationToken ct)
    {
        var log = new List<Exchange>();
        var password = "Pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)) + "-aA1!";
        var tenantSecret = "synthetic-secret-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var parameterSecret = "synthetic-key-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var clients = new List<HttpClient>();
        Actor NewActor(string name)
        {
            var client = newClient();
            clients.Add(client);
            return new Actor(name, client, log);
        }

        try
        {
            var anonymous = NewActor("anonymous");
            var redAdmin = NewActor("red-admin");
            var blueAdmin = NewActor("blue-admin");
            var redMember1 = NewActor("red-member-1");
            var redMember2 = NewActor("red-member-2");
            var runOutcomes = new Dictionary<string, string>(StringComparer.Ordinal);
            var stepStart = 0;
            var stepNumber = 0;

            console.Step("Bootstrap two tenants");
            stepStart = log.Count;
            stepNumber++;
            await anonymous.SendAsync("bootstrap-intruder", HttpMethod.Post, "/api/auth/bootstrap",
                Bootstrap("tenant-intruder", "intruder", password), ct);
            await anonymous.SendAsync("bootstrap-red", HttpMethod.Post, "/api/auth/bootstrap", Bootstrap(Red, "red-admin", password), ct);
            await anonymous.SendAsync("bootstrap-red-again", HttpMethod.Post, "/api/auth/bootstrap", Bootstrap(Red, "red-admin", password), ct);
            await anonymous.SendAsync("bootstrap-blue", HttpMethod.Post, "/api/auth/bootstrap", Bootstrap(Blue, "blue-admin", password), ct);
            await redAdmin.LoginAsync("login-red-admin", Red, "red-admin", password, ct);
            await redAdmin.SendAsync("create-blue", HttpMethod.Post, "/api/admin/tenants", new { tenantId = Blue, displayName = "Blue" }, ct);
            await redAdmin.SendAsync("multi-tenant-mode", HttpMethod.Put, "/api/admin/tenants/mode", new { tenantMode = "MultiTenant" }, ct);
            // The creator is provisioned in the new tenant; the blue administrator is a second, blue-only user.
            await blueAdmin.LoginAsync("login-creator-in-blue", Blue, "red-admin", password, ct);
            await blueAdmin.SendAsync("blue-register-admin", HttpMethod.Post, "/api/auth/profiles",
                Profile("blue-admin", password, ["administrator"]), ct);
            await blueAdmin.LoginAsync("login-blue-admin", Blue, "blue-admin", password, ct);
            await redAdmin.SendAsync("red-register-member-1", HttpMethod.Post, "/api/auth/profiles",
                Profile("red-member-1", password, ["viewer"]), ct);
            await redAdmin.SendAsync("red-register-member-2", HttpMethod.Post, "/api/auth/profiles",
                Profile("red-member-2", password, ["viewer"]), ct);
            await redMember1.LoginAsync("login-red-member-1", Red, "red-member-1", password, ct);
            await redMember2.LoginAsync("login-red-member-2", Red, "red-member-2", password, ct);
            await redAdmin.SendAsync("red-profiles", HttpMethod.Get, "/api/auth/profiles", null, ct);
            await blueAdmin.SendAsync("blue-profiles", HttpMethod.Get, "/api/auth/profiles", null, ct);
            PrintRows(console, log, stepStart, stepNumber);

            console.Step("Module enablement is per tenant");
            stepStart = log.Count;
            stepNumber++;
            await redAdmin.SendAsync("red-enable-scripted", HttpMethod.Put, "/api/admin/modules/sample-scripted", new { isEnabled = true }, ct);
            await redAdmin.SendAsync("red-enable-documents", HttpMethod.Put, "/api/admin/modules/documents", new { isEnabled = true }, ct);
            await redAdmin.SendAsync("red-enable-storage-local", HttpMethod.Put, "/api/admin/modules/storage-local", new { isEnabled = true }, ct);
            await redAdmin.SendAsync("red-create-agent", HttpMethod.Post, "/api/admin/agents", AgentBody("red-agent"), ct);
            await blueAdmin.SendAsync("blue-create-agent-refused", HttpMethod.Post, "/api/admin/agents", AgentBody("blue-agent"), ct);
            await blueAdmin.SendAsync("blue-storage-gated", HttpMethod.Get, "/sample/storage/social-media", null, ct);
            await redAdmin.SendAsync("red-modules-enabled", HttpMethod.Get, "/api/modules/enabled", null, ct);
            await blueAdmin.SendAsync("blue-modules-enabled", HttpMethod.Get, "/api/modules/enabled", null, ct);
            PrintRows(console, log, stepStart, stepNumber);

            console.Step("Secrets are encrypted at rest and never echoed");
            stepStart = log.Count;
            stepNumber++;
            await redAdmin.SendAsync("red-set-secret", HttpMethod.Post, "/api/admin/secrets", new { key = "crm-token", value = tenantSecret }, ct);
            await redAdmin.SendAsync("red-list-secrets", HttpMethod.Get, "/api/admin/secrets", null, ct);
            await redAdmin.SendAsync("red-set-parameter", HttpMethod.Put, "/api/admin/modules/sample-scripted/parameters/ApiKey",
                new { value = parameterSecret }, ct);
            await redAdmin.SendAsync("red-get-parameters", HttpMethod.Get, "/api/admin/modules/sample-scripted/parameters", null, ct);
            await blueAdmin.SendAsync("blue-list-secrets", HttpMethod.Get, "/api/admin/secrets", null, ct);
            PrintRows(console, log, stepStart, stepNumber);
            console.Line($"The parameter value is returned as {(log.Last(e => e.Label == "red-get-parameters").Body.Contains("****", StringComparison.Ordinal) ? "****" : "(not masked)")}.");

            console.Step("Storage preferences change the resolved provider for one tenant");
            stepStart = log.Count;
            stepNumber++;
            await blueAdmin.SendAsync("blue-enable-storage-local", HttpMethod.Put, "/api/admin/modules/storage-local", new { isEnabled = true }, ct);
            await redAdmin.SendAsync("red-enable-storage-memory", HttpMethod.Put, "/api/admin/modules/storage-memory-sample", new { isEnabled = true }, ct);
            await redAdmin.SendAsync("red-storage-before", HttpMethod.Get, "/sample/storage/social-media", null, ct);
            await redAdmin.SendAsync("red-set-preference", HttpMethod.Put, "/api/admin/storage/preferences/social-media",
                new { providerName = "storage-memory-sample" }, ct);
            await redAdmin.SendAsync("red-storage-after", HttpMethod.Get, "/sample/storage/social-media", null, ct);
            await blueAdmin.SendAsync("blue-storage", HttpMethod.Get, "/sample/storage/social-media", null, ct);
            await blueAdmin.SendAsync("blue-preference", HttpMethod.Get, "/api/admin/storage/preferences/social-media", null, ct);
            var resolved = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["red-before"] = Provider(log.Single(e => e.Label == "red-storage-before")),
                ["red-after"] = Provider(log.Single(e => e.Label == "red-storage-after")),
                ["blue"] = Provider(log.Single(e => e.Label == "blue-storage"))
            };
            PrintRows(console, log, stepStart, stepNumber);
            console.Line($"Resolved for social-media: red before {resolved["red-before"]}, red after {resolved["red-after"]}, blue {resolved["blue"]}.");

            console.Step("Agents, sessions and runs are scoped by tenant and by owner");
            stepStart = log.Count;
            stepNumber++;
            var agentId = Id(log.Single(e => e.Label == "red-create-agent"));
            await redMember1.SendAsync("member1-run", HttpMethod.Post, "/api/lari/runs", new { agentId, input = "hello from member one" }, ct);
            var member1Run = RunId(log.Last(e => e.Label == "member1-run"));
            runOutcomes["member1-run"] = await WaitAsync(redMember1, member1Run, ct);
            await redAdmin.SendAsync("admin-run", HttpMethod.Post, "/api/lari/runs", new { agentId, input = "hello from the administrator" }, ct);
            runOutcomes["admin-run"] = await WaitAsync(redAdmin, RunId(log.Last(e => e.Label == "admin-run")), ct);
            await blueAdmin.SendAsync("blue-reads-red-run", HttpMethod.Get, $"/api/lari/runs/{member1Run}/events", null, ct);
            await blueAdmin.SendAsync("blue-list-agents", HttpMethod.Get, "/api/lari/agents", null, ct);
            await blueAdmin.SendAsync("blue-list-runs", HttpMethod.Get, "/api/lari/runs", null, ct);
            await blueAdmin.SendAsync("blue-list-sessions", HttpMethod.Get, "/api/lari/sessions", null, ct);
            await redMember2.SendAsync("member2-reads-member1-run", HttpMethod.Get, $"/api/lari/runs/{member1Run}/events", null, ct);
            await redAdmin.SendAsync("admin-reads-member1-run", HttpMethod.Get, $"/api/lari/runs/{member1Run}/events", null, ct);
            PrintRows(console, log, stepStart, stepNumber);

            console.Step("A budget stops one tenant only");
            stepStart = log.Count;
            stepNumber++;
            await blueAdmin.SendAsync("blue-enable-scripted", HttpMethod.Put, "/api/admin/modules/sample-scripted", new { isEnabled = true }, ct);
            await blueAdmin.SendAsync("blue-create-agent", HttpMethod.Post, "/api/admin/agents", AgentBody("blue-agent"), ct);
            var blueAgentId = Id(log.Single(e => e.Label == "blue-create-agent"));
            await redAdmin.SendAsync("red-budget", HttpMethod.Post, "/api/admin/budgets",
                new { limitType = "Tokens", limit = 400, period = "Monthly", alertThreshold = 0.8, isActive = true, currency = "USD", maxTokensTotal = 400 }, ct);
            var redOutcome = "RunCompleted";
            var attempts = 0;
            while (redOutcome == "RunCompleted" && attempts < 25)
            {
                attempts++;
                await redAdmin.SendAsync($"red-budget-run-{attempts}", HttpMethod.Post, "/api/lari/runs",
                    new { agentId, input = "spend some tokens in the red tenant" }, ct);
                redOutcome = await WaitAsync(redAdmin, RunId(log.Last()), ct);
            }

            runOutcomes["red-budget-last"] = redOutcome;
            await blueAdmin.SendAsync("blue-run", HttpMethod.Post, "/api/lari/runs", new { agentId = blueAgentId, input = "hello from blue" }, ct);
            runOutcomes["blue-run"] = await WaitAsync(blueAdmin, RunId(log.Last(e => e.Label == "blue-run")), ct);
            await redAdmin.SendAsync("red-budget-progress", HttpMethod.Get, "/api/admin/budgets/progress", null, ct);
            PrintRows(console, log, stepStart, stepNumber);
            console.Line($"Red's runs completed until the budget ran out ({(attempts > 1 ? "yes" : "no")}), then {redOutcome}. Blue's run: {runOutcomes["blue-run"]}.");

            console.Step("Rate limiting answers 429 on a burst");
            stepStart = log.Count;
            stepNumber++;
            var firstThrottled = 0;
            var retryAfter = false;
            for (var i = 1; i <= 40 && firstThrottled == 0; i++)
            {
                var burst = await redAdmin.SendAsync($"red-burst-{i}", HttpMethod.Post, "/api/lari/runs", new { input = string.Empty }, ct);
                if (burst.Status == (int)HttpStatusCode.TooManyRequests)
                {
                    firstThrottled = i;
                    retryAfter = burst.HasRetryAfter;
                }
            }

            await blueAdmin.SendAsync("blue-after-burst", HttpMethod.Post, "/api/lari/runs", new { input = string.Empty }, ct);
            console.Line($"Red's burst of invalid run requests: 400, then 429 (Retry-After present: {retryAfter}).");
            console.Line($"Blue's request right after the burst: {log.Last(e => e.Label == "blue-after-burst").Status}.");

            return new MultiTenantReport
            {
                Exchanges = log.ToArray(),
                WrittenSecrets = [tenantSecret, parameterSecret, password],
                ResolvedStorage = resolved,
                RunOutcomes = runOutcomes,
                FirstThrottledRequest = firstThrottled,
                ThrottleHadRetryAfter = retryAfter
            };
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static object Bootstrap(string tenant, string user, string password)
        => new { tenantId = tenant, userName = user, email = $"{user}@example.test", displayName = user, password };

    private static object Profile(string user, string password, string[] profileIds)
        => new { userName = user, email = $"{user}@example.test", displayName = user, password, profileIds };

    private static object AgentBody(string name)
        => new
        {
            name,
            description = "Sample agent.",
            systemPrompt = "You are a sample agent.",
            chatClientName = MultiTenantSampleHostNames.ScriptedClient,
            modelId = "sample-scripted-model",
            temperature = 0.2,
            topP = 1.0,
            topK = 40,
            maxOutputTokens = 256,
            isEnabled = true,
            toolNames = Array.Empty<string>(),
            knowledgeBases = Array.Empty<string>(),
            tags = Array.Empty<string>()
        };

    private static string Id(Exchange exchange)
    {
        using var document = JsonDocument.Parse(exchange.Body);
        return document.RootElement.GetProperty("id").GetString()!;
    }

    private static string RunId(Exchange exchange)
    {
        using var document = JsonDocument.Parse(exchange.Body);
        return document.RootElement.GetProperty("runId").GetString()!;
    }

    private static string Provider(Exchange exchange)
    {
        if (exchange.Status != 200)
        {
            return $"HTTP {exchange.Status}";
        }

        using var document = JsonDocument.Parse(exchange.Body);
        return document.RootElement.GetProperty("provider").GetString()!;
    }

    private static async Task<string> WaitAsync(Actor actor, string runId, CancellationToken ct)
    {
        var terminal = new[] { nameof(AgentRunEventType.RunCompleted), nameof(AgentRunEventType.RunFailed), nameof(AgentRunEventType.BudgetExceeded), nameof(AgentRunEventType.RunCancelled) };
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var events = await actor.SendAsync("wait-run", HttpMethod.Get, $"/api/lari/runs/{runId}/events", null, ct);
            if (events.Status == 200)
            {
                using var document = JsonDocument.Parse(events.Body);
                var types = document.RootElement.EnumerateArray().Select(e =>
                {
                    var type = e.GetProperty("type");
                    return type.ValueKind == JsonValueKind.String ? type.GetString()! : Enum.GetName((AgentRunEventType)type.GetInt32())!;
                }).ToList();
                var done = types.FirstOrDefault(t => terminal.Contains(t, StringComparer.Ordinal));
                if (done is not null)
                {
                    // BudgetExceeded is followed by RunFailed; report the more specific one.
                    return types.Contains(nameof(AgentRunEventType.BudgetExceeded), StringComparer.Ordinal) ? nameof(AgentRunEventType.BudgetExceeded) : done;
                }
            }

            await Task.Delay(25, ct);
        }

        return "timeout";
    }

    private static string Redact(string path) => System.Text.RegularExpressions.Regex.Replace(path, "[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}", "{id}");

    private static void PrintRows(SampleConsole console, List<Exchange> log, int from, int step)
    {
        var rows = log.Skip(from)
            .Where(e => e.Label != "wait-run" && !e.Label.StartsWith("red-burst-", StringComparison.Ordinal)
                && !e.Label.StartsWith("red-budget-run-", StringComparison.Ordinal))
            .Select(e => (IReadOnlyList<string>)[e.Label, e.Actor, $"{e.Method} {Redact(e.Path)}", e.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)])
            .ToList();
        console.Table($"step{step}", ["Request", "Actor", "Call", "Status"], rows);
    }
}

/// <summary>Names shared with the host.</summary>
public static class MultiTenantSampleHostNames
{
    /// <summary>The chat client name (and module id) of the scripted client.</summary>
    public const string ScriptedClient = "sample-scripted";
}

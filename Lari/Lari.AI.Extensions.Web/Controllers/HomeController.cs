using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.AI.Api.Security;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Home;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Lari.AI.Api.Controllers;

/// <summary>Body of <c>PUT api/home/connection</c>. An absent token keeps the saved one, only while the address stays the same.</summary>
public sealed record SaveHomeConnectionRequest(string? BaseUrl, string? Token = null);

/// <summary>The connection as the API returns it. It never holds the token, only its last characters.</summary>
public sealed record HomeConnectionView(
    bool Configured, string? BaseUrl, string? TokenHint, DateTimeOffset? TokenSavedAt, string Status, DateTimeOffset? LastSeenAt, bool Unencrypted,
    string? NetworkAllows = null);

/// <summary>What a connection test found. <c>UpdateRecommended</c> marks a version of the home older than the recommended one.</summary>
public sealed record HomeTestView(
    string Status, string? Version, string? TimeZone, double? ResponseMilliseconds, int? EntityCount, string? Detail, bool UpdateRecommended);

/// <summary>An entity as an administrator sees it. <c>IsNew</c> means no administrator reviewed it yet.</summary>
public sealed record HomeEntityView(
    string EntityId, string Name, string? Area, string Domain, string? DeviceClass, string State, string Risk, string? RaisedRisk,
    bool SuspiciousName, bool IsNew, string? Unit = null);

/// <summary>The entities granted to a user or a profile.</summary>
public sealed record HomeGrantsBody(IReadOnlyList<string>? EntityIds, bool? Ignored = null);

/// <summary>Body of <c>PUT api/home/entities/{entityId}</c>. An absent risk removes the raise.</summary>
public sealed record SaveHomeEntityRequest(string? RaisedRisk = null);

/// <summary>The limits of the home, with the interval in seconds.</summary>
public sealed record HomeLimitsBody(
    int ActionsPerUserPerMinute, double MinEntityActionIntervalSeconds, int ApprovalRequestsPerUserPerHour, int LoopThreshold,
    int MaxListedEntities, int? AuditRetentionDays = null, int? NameMaxLength = null);

/// <summary>One record of the history of the home.</summary>
public sealed record HomeHistoryItem(
    Guid Id, DateTimeOffset At, string? UserId, string Profile, string Channel, bool Voice, bool VoiceRecognized, string EntityId,
    string Action, IReadOnlyDictionary<string, object?> Data, string Risk, string Result, string? StateBefore, string? StateAfter,
    string? Detail, double? DurationMilliseconds, string? ApprovalId);

/// <summary>A page of the history, newest first.</summary>
public sealed record HomeHistoryView(IReadOnlyList<HomeHistoryItem> Items, string? NextCursor);

/// <summary>
/// The home of the tenant at <c>api/home</c>: connection, discovery, who may use what, limits and history. Everything needs
/// <c>lari.integrations.manage</c>, except the history, where any signed-in user reads their own records. Answers 404 when the
/// host did not register the home.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/home")]
public sealed partial class HomeController(
    IHomeConnectionStore? connections = null,
    IHomeEntityGrantStore? grants = null,
    IHomeLimitsStore? limitsStore = null,
    IHomeAuditStore? history = null,
    IHomeAutomationClient? client = null,
    ISecretEncryptionService? encryption = null,
    IOptions<HomeOptions>? options = null,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
    IHomeProfileDirectory? people = null) : ControllerBase
{
    private const int MaxGrants = 2000;
    private static readonly Version RecommendedVersion = new(2026, 12, 2);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary><c>GET connection</c>. The saved connection, without the token.</summary>
    [HttpGet("connection")]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> GetConnection(CancellationToken cancellationToken)
        => connections is null ? NotFound() : Ok(View(await connections.GetAsync(TenantId, cancellationToken)));

    /// <summary><c>PUT connection</c>. Saves the only address the home is reached at and the token, encrypted.</summary>
    [HttpPut("connection")]
    [DenyPersonalToken]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> SaveConnection([FromBody] SaveHomeConnectionRequest request, CancellationToken cancellationToken)
    {
        if (connections is null || encryption is null)
        {
            return NotFound();
        }

        if (!Uri.TryCreate(request.BaseUrl?.Trim(), UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
            || url.UserInfo.Length > 0 || url.AbsolutePath != "/" || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            return Invalid("The address must be http or https, with server and port only.");
        }

        if (await RefusalAsync(url, cancellationToken) is { } refusal)
        {
            return Invalid(refusal);
        }

        var current = await connections.GetAsync(TenantId, cancellationToken);
        var token = request.Token?.Trim();
        HomeConnection connection;
        if (string.IsNullOrEmpty(token))
        {
            if (current is null)
            {
                return Invalid("Enter the access token of the home.");
            }

            // The saved token is never sent to an address it was not given for.
            if (current.BaseUrl != url)
            {
                return Invalid("Enter the token again when the address changes.");
            }

            connection = current;
        }
        else
        {
            if (token.Length is < 20 or > 4096 || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                return Invalid("The token must have 20 to 4096 characters and no spaces.");
            }

            var (cipher, iv) = encryption.Encrypt(token);
            connection = new HomeConnection(TenantId, url, new EncryptedValue(cipher, iv), token[^4..], _clock.GetUtcNow());
        }

        await connections.UpsertAsync(connection, cancellationToken);
        await AuditAsync("home", SecurityAuditAction.HomeConnectionChanged,
            $"Home connection saved, address {url.GetLeftPart(UriPartial.Authority)}, token {(string.IsNullOrEmpty(token) ? "kept" : "replaced")}.");
        return Ok(View(connection));
    }

    /// <summary><c>DELETE connection</c>. Removes the connection and its token. Returns 204 or 404.</summary>
    [HttpDelete("connection")]
    [DenyPersonalToken]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> DeleteConnection(CancellationToken cancellationToken)
    {
        if (connections is null || !await connections.DeleteAsync(TenantId, cancellationToken))
        {
            return NotFound();
        }

        await AuditAsync("home", SecurityAuditAction.HomeConnectionChanged, "Home connection removed.");
        return NoContent();
    }

    /// <summary><c>POST connection/test</c>. Tries the saved connection; the address is checked again first.</summary>
    [HttpPost("connection/test")]
    [DenyPersonalToken]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> Test(CancellationToken cancellationToken)
    {
        if (connections is null)
        {
            return NotFound();
        }

        if (client is null)
        {
            return Unavailable();
        }

        if (await connections.GetAsync(TenantId, cancellationToken) is not { } connection)
        {
            return Invalid("Connect a home first.");
        }

        if (await RefusalAsync(connection.BaseUrl, cancellationToken) is { } refusal)
        {
            return Invalid(refusal);
        }

        var probe = await client.ProbeAsync(TenantId, cancellationToken);
        var seen = probe.Status == HomeConnectionStatus.Connected ? _clock.GetUtcNow() : connection.LastSeenAt;
        await connections.SetHealthAsync(TenantId, new HomeHealth(probe.Status, seen), cancellationToken);
        var numbers = LeadingVersion().Match(probe.Version ?? string.Empty).Value;
        return Ok(new HomeTestView(
            Wire(probe.Status), probe.Version, probe.TimeZone, probe.ResponseTime?.TotalMilliseconds, probe.EntityCount, probe.Detail,
            Version.TryParse(numbers, out var version) && version < RecommendedVersion));
    }

    /// <summary><c>GET entities</c>. The entities of the home with the class each one has now.</summary>
    [HttpGet("entities")]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> Discover(CancellationToken cancellationToken)
    {
        if (grants is null)
        {
            return NotFound();
        }

        if (client is null)
        {
            return Unavailable();
        }

        var settings = (await grants.ListSettingsAsync(TenantId, cancellationToken))
            .ToDictionary(item => item.EntityId, StringComparer.Ordinal);
        var entities = await client.ListEntitiesAsync(TenantId, cancellationToken);
        return Ok(entities.OrderBy(entity => entity.EntityId, StringComparer.Ordinal).Select(entity =>
        {
            var saved = settings.GetValueOrDefault(entity.EntityId);
            var risk = HomeRiskClassifier.ClassifyEntity(entity.Domain, entity.DeviceClass);
            risk = HomeRiskClassifier.IsReadOnlyByDefault(entity.Domain)
                ? HomeRiskClass.Read
                : HomeRiskRules.Apply(entity.Domain, risk, saved?.RaisedRisk);

            return new HomeEntityView(
                entity.EntityId, entity.Name, entity.Area, entity.Domain, entity.DeviceClass, entity.State, Wire(risk),
                saved?.RaisedRisk is { } value ? Wire(value) : null, entity.HasSuspiciousName, saved?.ReviewedAt is null,
                entity.Attributes.GetValueOrDefault("unit_of_measurement") as string);
        }).ToArray());
    }

    /// <summary><c>PUT entities/{entityId}</c>. Marks the entity as reviewed and raises its class, or removes the raise.</summary>
    [HttpPut("entities/{entityId}")]
    [DenyPersonalToken]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> SaveEntity(string entityId, [FromBody] SaveHomeEntityRequest request, CancellationToken cancellationToken)
    {
        if (grants is null)
        {
            return NotFound();
        }

        HomeRiskClass? raised = null;
        if (!string.IsNullOrWhiteSpace(request.RaisedRisk))
        {
            if (!TryName(request.RaisedRisk, out HomeRiskClass parsed) || parsed == HomeRiskClass.Read)
            {
                return Invalid("The risk must be low, medium or high.");
            }

            raised = parsed;
        }

        if (!EntityId().IsMatch(entityId))
        {
            return Invalid($"Unknown entity '{Short(entityId)}'.");
        }

        // A raise below the class of the entity would be saved and change nothing.
        if (raised is { } chosen && client is not null
            && (await client.ListEntitiesAsync(TenantId, cancellationToken)).FirstOrDefault(item => item.EntityId == entityId) is { } known
            && HomeRiskClassifier.ClassifyEntity(known.Domain, known.DeviceClass) > chosen)
        {
            return Invalid("The risk can only be raised above the class of the entity.");
        }

        await grants.UpsertSettingsAsync(
            TenantId, new HomeEntitySettings(entityId) { RaisedRisk = raised, ReviewedAt = _clock.GetUtcNow() }, cancellationToken);
        return NoContent();
    }

    /// <summary><c>GET grants/users/{userId}</c>. The list of a user.</summary>
    [HttpGet("grants/users/{userId}")]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> GetUserGrants(string userId, CancellationToken cancellationToken)
    {
        if (UserSubject(userId) is not { } subject)
            return Invalid("The user id is not valid.");

        var result = await GetGrantsAsync(subject, cancellationToken);
        // A visitor only uses the list of the visitor profile: say so before a list that changes nothing is saved.
        return people is not null && result is OkObjectResult { Value: HomeGrantsBody body }
            ? Ok(body with { Ignored = await people.ProfileOfAsync(TenantId, userId, cancellationToken) == HomeProfile.Guest })
            : result;
    }

    /// <summary><c>PUT grants/users/{userId}</c>. Replaces the list of a user.</summary>
    [HttpPut("grants/users/{userId}")]
    [DenyPersonalToken]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> SaveUserGrants(string userId, [FromBody] HomeGrantsBody request, CancellationToken cancellationToken)
        => UserSubject(userId) is { } subject
            ? await SaveGrantsAsync(subject, "user " + userId, userId, request, cancellationToken)
            : Invalid("The user id is not valid.");

    /// <summary><c>GET grants/profiles/{profile}</c>. The list of a profile.</summary>
    [HttpGet("grants/profiles/{profile}")]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> GetProfileGrants(string profile, CancellationToken cancellationToken)
        => TryName(profile, out HomeProfile parsed)
            ? await GetGrantsAsync(HomeGrantSubject.For(parsed), cancellationToken)
            : Invalid("The profile must be adult, child or guest.");

    /// <summary><c>PUT grants/profiles/{profile}</c>. Replaces the list of a profile.</summary>
    [HttpPut("grants/profiles/{profile}")]
    [DenyPersonalToken]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> SaveProfileGrants(string profile, [FromBody] HomeGrantsBody request, CancellationToken cancellationToken)
        => TryName(profile, out HomeProfile parsed)
            ? await SaveGrantsAsync(HomeGrantSubject.For(parsed), "profile " + Wire(parsed), Wire(parsed), request, cancellationToken)
            : Invalid("The profile must be adult, child or guest.");

    /// <summary><c>GET limits</c>. The limits in force.</summary>
    [HttpGet("limits")]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> GetLimits(CancellationToken cancellationToken)
        => limitsStore is null
            ? NotFound()
            : Ok(View(await limitsStore.GetAsync(TenantId, cancellationToken) ?? (options?.Value ?? new HomeOptions()).DefaultLimits));

    /// <summary><c>PUT limits</c>. Saves the limits of the tenant. 400 names the values out of range.</summary>
    [HttpPut("limits")]
    [DenyPersonalToken]
    [Authorize(Policy = LariPermissions.IntegrationsManage)]
    public async Task<IActionResult> SaveLimits([FromBody] HomeLimitsBody request, CancellationToken cancellationToken)
    {
        if (limitsStore is null)
        {
            return NotFound();
        }

        var seconds = request.MinEntityActionIntervalSeconds;
        // A client that does not send the two optional values keeps what was saved.
        var saved = await limitsStore.GetAsync(TenantId, cancellationToken);
        var limits = new HomeLimits
        {
            ActionsPerUserPerMinute = request.ActionsPerUserPerMinute,
            // A value a TimeSpan cannot hold becomes zero, which is out of range.
            MinEntityActionInterval = seconds is >= 0 and <= 3600 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero,
            ApprovalRequestsPerUserPerHour = request.ApprovalRequestsPerUserPerHour,
            LoopThreshold = request.LoopThreshold,
            MaxListedEntities = request.MaxListedEntities,
            AuditRetentionDays = request.AuditRetentionDays ?? saved?.AuditRetentionDays,
            NameMaxLength = request.NameMaxLength ?? saved?.NameMaxLength
        };
        if (limits.Validate() is { Count: > 0 } invalid)
        {
            return Invalid($"These values are out of range: {string.Join(", ", invalid)}.");
        }

        await limitsStore.UpsertAsync(TenantId, limits, cancellationToken);
        return Ok(View(limits));
    }

    // A confirmation record only says a question was asked. What became of it is in the records that follow: an answer within the
    // lifetime of the question (the run may take a while to write it), else it expired.
    private async Task<IReadOnlyList<HomeAuditEntry>> ResolveConfirmationsAsync(
        IReadOnlyList<HomeAuditEntry> page, string? userId, CancellationToken cancellationToken)
    {
        var asked = page.Where(IsQuestion).ToList();
        if (asked.Count == 0)
        {
            return page;
        }

        var lifetime = (options?.Value ?? new HomeOptions()).ConfirmationLifetime;
        var window = lifetime + TimeSpan.FromMinutes(1);
        var filter = new HomeAuditFilter { UserId = userId, From = asked.Min(entry => entry.At), Before = asked.Max(entry => entry.At) + window, Limit = 200 };
        var later = new List<HomeAuditEntry>();
        do
        {
            var found = await history!.QueryAsync(TenantId, filter, cancellationToken);
            later.AddRange(found.Items);
            filter = filter with { Cursor = found.NextCursor };
        }
        while (filter.Cursor is not null);

        var now = _clock.GetUtcNow();
        return page.Select(entry => !IsQuestion(entry) ? entry
            : later.Where(other => SameRequest(entry, other) && other.At > entry.At && other.At <= entry.At + window)
                    .OrderBy(other => other.At).FirstOrDefault() is { } next && IsAnswer(next)
                ? entry with { Detail = "confirmation_confirmed" }
                : now > entry.At + lifetime ? entry with { Detail = "confirmation_expired" } : entry).ToList();

        static bool IsQuestion(HomeAuditEntry entry) => entry is { Result: HomeAuditResult.Pending, Detail: "confirmation" };

        // Asking again is another question, not an answer; a limit is only reached after the yes was accepted.
        static bool IsAnswer(HomeAuditEntry entry)
            => entry.ApprovalId?.StartsWith("confirmation:", StringComparison.Ordinal) == true || entry.Detail == "home_limit";

        static bool SameRequest(HomeAuditEntry question, HomeAuditEntry other)
            => other.Actor.UserId == question.Actor.UserId && other.Actor.Channel == question.Actor.Channel
                && other.EntityId == question.EntityId && other.Action == question.Action
                && Values(other) == Values(question);

        static string Values(HomeAuditEntry entry)
            => JsonSerializer.Serialize(entry.Data.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    /// <summary><c>GET history</c>. Who did what. Without <c>lari.integrations.manage</c> only the caller's own records.</summary>
    [HttpGet("history")]
    public async Task<IActionResult> History(
        [FromQuery] string? userId = null, [FromQuery] string? entityId = null, [FromQuery] string? channel = null,
        [FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? before = null, [FromQuery] string? cursor = null,
        [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        if (history is null)
        {
            return NotFound();
        }

        HomeChannel? parsedChannel = null;
        if (!string.IsNullOrWhiteSpace(channel))
        {
            if (!TryName(channel, out HomeChannel parsed))
            {
                return Invalid("The channel is not known.");
            }

            parsedChannel = parsed;
        }

        if (!LariAuthorization.Has(User, LariPermissions.IntegrationsManage))
        {
            // An empty id would mean "everyone" to the store.
            if (UserId.Length == 0)
            {
                return Forbid();
            }

            userId = UserId;
        }

        var page = await history.QueryAsync(
            TenantId,
            new HomeAuditFilter
            {
                UserId = Clean(userId),
                EntityId = Clean(entityId),
                Channel = parsedChannel,
                From = from,
                Before = before,
                Cursor = Clean(cursor),
                Limit = Math.Clamp(limit, 1, 200)
            },
            cancellationToken);
        var items = await ResolveConfirmationsAsync(page.Items, Clean(userId), cancellationToken);
        return Ok(new HomeHistoryView(
            items.Select(entry => new HomeHistoryItem(
                entry.Id, entry.At, entry.Actor.UserId, Wire(entry.Actor.Profile), Wire(entry.Actor.Channel), entry.Actor.IsVoice,
                entry.Actor.VoiceRecognized, entry.EntityId, entry.Action, entry.Data, Wire(entry.Risk), Wire(entry.Result),
                entry.StateBefore, entry.StateAfter, entry.Detail, entry.Duration?.TotalMilliseconds, entry.ApprovalId)).ToArray(),
            page.NextCursor));
    }

    private async Task<IActionResult> GetGrantsAsync(HomeGrantSubject subject, CancellationToken cancellationToken)
        => grants is null
            ? NotFound()
            : Ok(new HomeGrantsBody((await grants.GetGrantsAsync(TenantId, subject, cancellationToken)).Order(StringComparer.Ordinal).ToArray()));

    private async Task<IActionResult> SaveGrantsAsync(
        HomeGrantSubject subject, string label, string identifier, HomeGrantsBody request, CancellationToken cancellationToken)
    {
        if (grants is null)
        {
            return NotFound();
        }

        if (request.EntityIds is not { Count: <= MaxGrants } requested || requested.Any(string.IsNullOrWhiteSpace))
        {
            return Invalid("The list is required and holds at most 2000 entity ids.");
        }

        var wanted = requested.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var current = await grants.GetGrantsAsync(TenantId, subject, cancellationToken);
        var added = wanted.Where(id => !current.Contains(id)).ToArray();
        if (added.Length > 0)
        {
            // Only an entity the home has can be added, so nothing is granted ahead of a device that appears later.
            if (client is null)
            {
                return Unavailable();
            }

            var known = (await client.ListEntitiesAsync(TenantId, cancellationToken)).Select(entity => entity.EntityId)
                .ToHashSet(StringComparer.Ordinal);
            if (added.FirstOrDefault(id => !known.Contains(id)) is { } unknown)
            {
                return Invalid($"Unknown entity '{Short(unknown)}'.");
            }
        }

        await grants.SetGrantsAsync(TenantId, subject, wanted, cancellationToken);
        await AuditAsync(identifier, SecurityAuditAction.HomeGrantsChanged,
            $"Home entities of {label}: {wanted.Length}, {added.Length} added, {current.Count(id => !wanted.Contains(id))} removed.");
        return Ok(new HomeGrantsBody(wanted));
    }

    // Why the home may not be at this address, or null.
    private async Task<string?> RefusalAsync(Uri url, CancellationToken cancellationToken)
    {
        var host = url.IdnHost;
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal)
                ? [literal]
                : await (resolver?.Invoke(host, cancellationToken) ?? Dns.GetHostAddressesAsync(host, cancellationToken));
        }
        catch (Exception exception) when (exception is System.Net.Sockets.SocketException or ArgumentException)
        {
            addresses = [];
        }

        if (addresses.Length == 0)
        {
            return host.TrimEnd('.').EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                ? "Names ending in .local are not found from inside the cluster Lari runs in. Use the IP address of Home Assistant."
                : "The host name of the home could not be resolved.";
        }

        return HomeAddressPolicy.Refusal(url, addresses, options?.Value ?? new HomeOptions());
    }

    private async Task AuditAsync(string identifier, SecurityAuditAction action, string detail)
    {
        if (audit is not null)
        {
            // Not the request token: the change is made, so its trace must be written.
            await audit.RecordAsync(
                new SecurityAuditEntry(Guid.CreateVersion7(), TenantId, UserId, identifier, action, detail, _clock.GetUtcNow()),
                CancellationToken.None);
        }
    }

    private HomeConnectionView View(HomeConnection? connection)
        => connection is null
            ? new(false, null, null, null, Wire(HomeConnectionStatus.NotConfigured), null, false, options?.Value.NetworkAllowedAddress)
            : new(true, connection.BaseUrl.GetLeftPart(UriPartial.Authority), connection.TokenHint, connection.TokenSavedAt,
                Wire(connection.Status), connection.LastSeenAt, connection.BaseUrl.Scheme == Uri.UriSchemeHttp,
                options?.Value.NetworkAllowedAddress);

    private HomeLimitsBody View(HomeLimits limits)
        => new(limits.ActionsPerUserPerMinute, limits.MinEntityActionInterval.TotalSeconds, limits.ApprovalRequestsPerUserPerHour,
            limits.LoopThreshold, limits.MaxListedEntities,
            limits.AuditRetentionDays ?? Math.Clamp((int)(options?.Value ?? new HomeOptions()).AuditRetention.TotalDays, 7, 730),
            limits.NameMaxLength ?? Math.Clamp((options?.Value ?? new HomeOptions()).NameMaxLength, 20, HomeLimits.LongestName));

    private static HomeGrantSubject? UserSubject(string userId)
        => string.IsNullOrWhiteSpace(userId) || userId.Length > 128 ? null : HomeGrantSubject.User(userId);

    // Enum values travel in camel case.
    private static string Wire<T>(T value) where T : struct, Enum
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static bool TryName<T>(string text, out T value) where T : struct, Enum
    {
        foreach (var candidate in Enum.GetValues<T>())
        {
            if (string.Equals(candidate.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string Short(string text) => text.Length > 80 ? text[..80] : text;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private BadRequestObjectResult Invalid(string message) => BadRequest(new { message });

    private ObjectResult Unavailable() => StatusCode(503, new { message = "The home integration is not available on this host." });

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    [GeneratedRegex(@"^[a-z0-9_]{1,64}\.[a-z0-9_]{1,128}\z")]
    private static partial Regex EntityId();

    [GeneratedRegex(@"^[0-9]{1,4}\.[0-9]{1,4}(\.[0-9]{1,4})?")]
    private static partial Regex LeadingVersion();
}

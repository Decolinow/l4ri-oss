using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Identity.Authorization;

/// <summary>
/// Builds the permission catalogue from in-process registries only (never a store, never Redis) and memoizes it per tenant for 60 seconds.
/// Tool-declared permissions come from the tools visible to the tenant, so one tenant never learns another's tool inventory. A tool or
/// module id that collides with a platform id, uses the <c>lari.</c> namespace or does not match the id pattern is ignored.
/// </summary>
public sealed class PermissionCatalogService : IPermissionCatalog
{
    /// <summary>Most declaring modules listed for one catalog entry.</summary>
    public const int MaxDeclaredByPerEntry = 20;
    /// <summary>How long the built catalog is reused.</summary>
    public static readonly TimeSpan MemoLifetime = TimeSpan.FromSeconds(60);

    private const string ToolsAreaId = LariPermissionCatalog.ToolsArea;
    private const string ModulesAreaId = "modules";

    private readonly IToolRegistry? _tools;
    private readonly IReadOnlyList<IPermissionCatalogContributor> _contributors;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (DateTimeOffset BuiltAt, PermissionCatalogSnapshot Snapshot)> _memo = new(StringComparer.Ordinal);

    /// <summary>Creates the service; the tool registry, the contributors and the clock are optional.</summary>
    public PermissionCatalogService(
        IToolRegistry? tools = null,
        IEnumerable<IPermissionCatalogContributor>? contributors = null,
        TimeProvider? clock = null)
    {
        _tools = tools;
        _contributors = (contributors ?? []).ToArray();
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<PermissionCatalogSnapshot> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenant = string.IsNullOrWhiteSpace(tenantId) ? string.Empty : tenantId.Trim().ToLowerInvariant();
        var now = _clock.GetUtcNow();
        if (_memo.TryGetValue(tenant, out var cached) && now - cached.BuiltAt < MemoLifetime)
        {
            return cached.Snapshot;
        }

        var snapshot = await BuildAsync(tenant, cancellationToken);
        _memo[tenant] = (now, snapshot);
        return snapshot;
    }

    /// <inheritdoc />
    public void Invalidate(string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            _memo.Clear();
            return;
        }

        _memo.TryRemove(tenantId.Trim().ToLowerInvariant(), out _);
    }

    private async ValueTask<PermissionCatalogSnapshot> BuildAsync(string tenant, CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, PermissionCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in LariPermissionCatalog.Platform)
        {
            entries[definition.Id] = new PermissionCatalogEntry(
                definition.Id,
                definition.AreaId,
                definition.Label,
                definition.Description,
                PermissionSources.Platform,
                definition.HostLevel,
                [])
            {
                Governance = definition.Governance
            };
        }

        var declared = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        if (_tools is not null)
        {
            IReadOnlyList<ToolDescriptor> tools = await _tools.ListAsync(ToolQuery.All, tenant, cancellationToken);
            foreach (var tool in tools)
            {
                foreach (var permission in tool.RequiredPermissions)
                {
                    var id = permission?.Trim().ToLowerInvariant() ?? string.Empty;
                    if (!IsListable(id, entries))
                    {
                        continue;
                    }

                    if (!declared.TryGetValue(id, out var names))
                    {
                        names = new SortedSet<string>(StringComparer.Ordinal);
                        declared[id] = names;
                    }

                    names.Add(tool.Name);
                }
            }
        }

        foreach (var (id, names) in declared)
        {
            entries[id] = new PermissionCatalogEntry(
                id,
                ToolsAreaId,
                id,
                $"Required by the tool{(names.Count == 1 ? string.Empty : "s")} {string.Join(", ", names.Take(3))}{(names.Count > 3 ? ", ..." : string.Empty)}.",
                PermissionSources.Tool,
                HostLevel: false,
                names.Take(MaxDeclaredByPerEntry).ToArray());
        }

        var extraAreas = new Dictionary<string, PermissionArea>(StringComparer.Ordinal);
        foreach (var contributor in _contributors)
        {
            IReadOnlyList<PermissionContribution> contributions;
            try
            {
                contributions = contributor.GetPermissions(tenant);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A faulty module must not take the catalogue down; its permissions are simply not listed.
                continue;
            }

            foreach (var contribution in contributions)
            {
                var id = contribution.Id?.Trim().ToLowerInvariant() ?? string.Empty;
                if (contribution.RestrictedGrant
                    && AccessProfileRules.IsValidPermissionId(id)
                    && !LariPermissionCatalog.IsPlatformNamespace(id)
                    && entries.TryGetValue(id, out var listed)
                    && listed.Source == PermissionSources.Module)
                {
                    // Another contributor listed the id first: the flag must not depend on the order, so any contributor can restrict it.
                    entries[id] = listed with { RestrictedGrant = true };
                    continue;
                }

                if (!IsListable(id, entries, allowExistingTool: true))
                {
                    continue;
                }

                var areaId = string.IsNullOrWhiteSpace(contribution.AreaId) ? ModulesAreaId : contribution.AreaId.Trim().ToLowerInvariant();
                if (!LariPermissionCatalog.Areas.Any(area => area.Id == areaId) && !extraAreas.ContainsKey(areaId))
                {
                    extraAreas[areaId] = new PermissionArea(
                        areaId,
                        string.IsNullOrWhiteSpace(contribution.AreaLabel) ? "Modules" : contribution.AreaLabel.Trim(),
                        Order: areaId == ModulesAreaId ? 60 : 70);
                }

                var existingDeclaredBy = entries.TryGetValue(id, out var existing) ? existing.DeclaredBy : [];
                entries[id] = new PermissionCatalogEntry(
                    id,
                    areaId,
                    contribution.Label,
                    contribution.Description,
                    PermissionSources.Module,
                    HostLevel: false,
                    existingDeclaredBy)
                {
                    RestrictedGrant = contribution.RestrictedGrant
                };
            }
        }

        var areas = LariPermissionCatalog.Areas.Concat(extraAreas.Values)
            .Where(area => area.Id != LariPermissionCatalog.HostArea)
            .OrderBy(area => area.Order)
            .ThenBy(area => area.Label, StringComparer.Ordinal)
            .Select(area => new PermissionCatalogArea(
                area.Id,
                area.Label,
                area.Order,
                entries.Values
                    .Where(entry => !entry.HostLevel && entry.AreaId == area.Id)
                    .OrderBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(entry => entry.Id, StringComparer.Ordinal)
                    .ToArray()))
            .Where(area => area.Permissions.Count > 0)
            .ToArray();
        // Platform entries keep the catalogue order inside their area (not alphabetical): re-sort them by their position in the table.
        areas = areas.Select(area => area with { Permissions = SortPlatformFirst(area.Permissions) }).ToArray();
        var hostLevel = entries.Values.Where(entry => entry.HostLevel).OrderBy(entry => entry.Id, StringComparer.Ordinal).ToArray();
        return new PermissionCatalogSnapshot(areas, hostLevel);
    }

    private static IReadOnlyList<PermissionCatalogEntry> SortPlatformFirst(IReadOnlyList<PermissionCatalogEntry> entries)
    {
        var order = LariPermissionCatalog.Platform.Select((definition, index) => (definition.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index, StringComparer.OrdinalIgnoreCase);
        return entries
            .OrderBy(entry => order.TryGetValue(entry.Id, out var index) ? index : int.MaxValue)
            .ThenBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsListable(string id, Dictionary<string, PermissionCatalogEntry> entries, bool allowExistingTool = false)
    {
        if (!AccessProfileRules.IsValidPermissionId(id) || LariPermissionCatalog.IsPlatformNamespace(id))
        {
            return false;
        }

        return !entries.TryGetValue(id, out var existing) || (allowExistingTool && existing.Source == PermissionSources.Tool);
    }
}

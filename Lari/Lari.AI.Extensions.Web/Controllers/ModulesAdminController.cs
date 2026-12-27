using Lari.AI.Api.Security;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Reports which optional extension packages (model providers, vector
/// storage, persistence, document parsing) are wired into this host, and
/// lets an administrator toggle whether each one is available to their
/// tenant plus configure its declared parameters — enforced at the domain
/// layer, not just here.
/// A parameter pinned via host configuration is reported read-only and rejects writes.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.SystemConfigure)]
[RequireTenantClaim]
[Route("api/admin/modules")]
public sealed class ModulesAdminController : ControllerBase
{
    private readonly IModuleRegistry _moduleRegistry;
    private readonly IModuleEnablementStore _enablement;
    private readonly IModuleConfigStore? _configStore;
    private readonly ISecretEncryptionService? _encryptionService;
    private readonly ICapabilityBackendBindingStore? _bindingStore;
    private readonly IConfiguration _configuration;
    private readonly IModuleActivationService? _activationService;
    private readonly IPermissionCatalog? _permissionCatalog;

    /// <summary>Creates the controller. Only the registry, the enablement store and the configuration are mandatory.</summary>
    /// <param name="moduleRegistry">Lists the modules wired into this host.</param>
    /// <param name="enablement">Per-tenant enablement records.</param>
    /// <param name="configuration">Host configuration, used to detect parameters pinned by the host.</param>
    /// <param name="configStore">Per-tenant parameter values. When <see langword="null"/>, parameter and
    /// active-store writes answer <c>501</c>.</param>
    /// <param name="encryptionService">Encrypts secret parameter values on write and decrypts them when
    /// resolving.</param>
    /// <param name="bindingStore">Capability backend bindings. When <see langword="null"/>, the binding endpoints
    /// answer <c>501</c>.</param>
    /// <param name="activationService">When present, enablement changes run the module activation handlers;
    /// otherwise the store is written directly.</param>
    /// <param name="permissionCatalog">Its tenant entry is invalidated after an enablement change.</param>
    public ModulesAdminController(
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablement,
        IConfiguration configuration,
        IModuleConfigStore? configStore = null,
        ISecretEncryptionService? encryptionService = null,
        ICapabilityBackendBindingStore? bindingStore = null,
        IModuleActivationService? activationService = null,
        IPermissionCatalog? permissionCatalog = null)
    {
        _moduleRegistry = moduleRegistry;
        _enablement = enablement;
        _configuration = configuration;
        _configStore = configStore;
        _encryptionService = encryptionService;
        _bindingStore = bindingStore;
        _activationService = activationService;
        _permissionCatalog = permissionCatalog;
    }

    /// <summary>
    /// <c>GET api/admin/modules</c>. Lists every module wired into this host with the tenant's enablement state,
    /// its category, whether it is core, the required category, the host configuration key (core modules only)
    /// and the names of required parameters that still resolve to no value. A core module always reports enabled;
    /// modules never changed by anyone report no <c>UpdatedAt</c>/<c>UpdatedBy</c>. Ordered by category, then
    /// name.
    /// </summary>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>200</c> with a JSON array of module objects.</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var wired = WiredModules();
        var enablement = await _enablement.ListAsync(TenantId, cancellationToken);
        var enablementByName = enablement.ToDictionary(
            record => record.ModuleName, StringComparer.OrdinalIgnoreCase);

        var responses = new List<object>(wired.Count);
        foreach (var module in wired)
        {
            // A module nobody ever changed has no stored record: it reports no update time instead of "now".
            var stored = enablementByName.GetValueOrDefault(module.Name);
            var record = stored ?? ModuleEnablementRecord.CreateDefault(TenantId, module.Name);
            var missing = await MissingRequiredParametersAsync(module, cancellationToken);
            responses.Add(ToResponse(module, record, hasBeenChanged: stored is not null, missing));
        }

        return Ok(responses);
    }

    /// <summary>
    /// Which backend holds this host's core state, derived from what is registered (the implementation of
    /// <see cref="IUserAccessStore"/>): <c>memory</c>, <c>redis</c>, <c>mongodb</c>, <c>postgresql</c> or <c>custom</c>.
    /// </summary>
    [HttpGet("persistence")]
    public IActionResult GetPersistence()
    {
        Type? storeType = null;
        try
        {
            storeType = HostPersistence.StoreTypeOf(HttpContext?.RequestServices.GetService<IUserAccessStore>());
        }
        catch (Exception)
        {
            // A store that cannot be built right now (backend down) is reported as a custom store, not as an error page.
        }

        var info = HostPersistence.Describe(storeType);
        HostPersistenceCoverage? coverageInfo = null;
        try
        {
            coverageInfo = HttpContext?.RequestServices is { } provider ? HostPersistence.DescribeCoverage(provider) : null;
        }
        catch (Exception)
        {
        }

        return Ok(new
        {
            backend = info.Backend,
            displayName = info.DisplayName,
            isDurable = info.IsDurable,
            configurationKey = info.ConfigurationKey,
            storeType = info.StoreType,
            coverage = coverageInfo is null ? null : new { durable = coverageInfo.Durable, inMemory = coverageInfo.InMemory },
        });
    }

    private async Task<string[]> MissingRequiredParametersAsync(ModuleDescriptor module, CancellationToken cancellationToken)
    {
        // A core module's parameters are managed by the host (read-only), never filled in per tenant. The same holds for a
        // read-only parameter of any module (for example the Redis connection string the host was started with): the
        // tenant cannot fill it in, so it never makes the module "need configuration".
        if (module.IsCore || !module.Parameters.Any(parameter => parameter.IsRequired && !parameter.IsReadOnly))
        {
            return [];
        }

        var resolved = await ModuleParameterResolver.ResolveAsync(
            module, TenantId, module.Name, _configStore, _configuration, _encryptionService, cancellationToken);
        return module.Parameters
            .Where(parameter => parameter.IsRequired
                && !parameter.IsReadOnly
                && (!resolved.TryGetValue(parameter.Name, out var value) || string.IsNullOrWhiteSpace(value)))
            .Select(parameter => parameter.Name)
            .ToArray();
    }

    /// <summary>
    /// <c>PUT api/admin/modules/{name}</c>. Enables or disables a wired module for the tenant, recording the
    /// caller's name identifier as the updater and invalidating the tenant's permission catalogue. Goes through
    /// the activation service when registered, so enabling dispatches module activation handlers.
    /// </summary>
    /// <param name="name">Module name from the route (case-insensitive).</param>
    /// <param name="request">Body with <c>IsEnabled</c>.</param>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>200</c> with the updated module object; <c>404</c> when the module is not wired; <c>409</c>
    /// when disabling a core module, or when enabling a module whose required category has no enabled module for
    /// the tenant.</returns>
    [HttpPut("{name}")]
    public async Task<IActionResult> Update(
        string name,
        [FromBody] UpdateModuleEnablementRequest request,
        CancellationToken cancellationToken)
    {
        var module = WiredModules()
            .FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (module is null)
        {
            return NotFound(new { message = $"Module '{name}' is not wired into this host." });
        }

        // C2:
        // an IsCore module (core storage — the framework cannot run without one)
        // was previously "disable-able" through this endpoint with zero actual
        // effect, since nothing consumes tenant enablement for core storage use —
        // a confusing no-op, not a safe one. Enabling is never blocked; only
        // turning one off is refused.
        if (!request.IsEnabled && module.IsCore)
        {
            return Conflict(new
            {
                message = $"Module '{module.Name}' is configured by the host and cannot be disabled here."
            });
        }

        // M3: a module
        // declaring RequiredCategory (e.g. a Streaming sink needs an
        // EventBus) can't be enabled unless something in that category is
        // already enabled for this tenant — refused with a clear error, not
        // a silent no-op that would leave the module "enabled" but inert.
        if (request.IsEnabled && module.RequiredCategory is { } requiredCategory)
        {
            var enablement = await _enablement.ListAsync(TenantId, cancellationToken);
            var enabledNames = enablement
                .Where(record => record.IsEnabled)
                .Select(record => record.ModuleName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hasRequiredCategoryEnabled = WiredModules()
                .Any(candidate => candidate.Category == requiredCategory
                    && enabledNames.Contains(candidate.Name));
            if (!hasRequiredCategoryEnabled)
            {
                return Conflict(new
                {
                    message = $"Module '{module.Name}' requires a '{requiredCategory}' module to be enabled first."
                });
            }
        }

        var updatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";

        // Route through IModuleActivationService (when wired) so a
        // disabled→enabled transition dispatches any registered
        // IModuleActivationHandler for this module (e.g. seeding a module's
        // default agents/tools — see the module activation contract).
        // Falls back to the direct store call when no activation service is
        // registered (e.g. existing tests constructing this controller
        // directly), which preserves prior behavior unchanged.
        if (_activationService is not null)
        {
            await _activationService.SetEnabledAsync(TenantId, module.Name, request.IsEnabled, updatedBy, cancellationToken);
        }
        else
        {
            await _enablement.UpsertAsync(
                new ModuleEnablementRecord(TenantId, module.Name, request.IsEnabled, DateTimeOffset.UtcNow, updatedBy),
                cancellationToken);
        }

        // The permission catalogue lists what the modules enabled for the tenant contribute.
        _permissionCatalog?.Invalidate(TenantId);

        var record = await _enablement.GetAsync(TenantId, module.Name, cancellationToken);
        return Ok(ToResponse(module, record, hasBeenChanged: true, await MissingRequiredParametersAsync(module, cancellationToken)));
    }

    /// <summary>
    /// <c>POST api/admin/modules/{name}/replay-activation</c>. Runs the activation handlers of a module that is already enabled for the
    /// tenant again, so a tenant that enabled it on an earlier version receives the new default agents and tools without switching the
    /// module off and on. The handlers are idempotent.
    /// </summary>
    /// <returns><c>200</c> with the module object; <c>404</c> when the module is not wired; <c>409</c> when it is not enabled for the
    /// tenant; <c>501</c> when the host has no activation service.</returns>
    [HttpPost("{name}/replay-activation")]
    public async Task<IActionResult> ReplayActivation(string name, CancellationToken cancellationToken)
    {
        var module = WiredModules()
            .FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (module is null)
        {
            return NotFound(new { message = $"Module '{name}' is not wired into this host." });
        }

        if (_activationService is null)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host does not run module activation handlers." });
        }

        var record = await _enablement.GetAsync(TenantId, module.Name, cancellationToken);
        if (record?.IsEnabled != true && !module.IsCore)
        {
            return Conflict(new { message = $"Module '{module.Name}' is not enabled: enable it instead." });
        }

        await _activationService.ReplayActivationAsync(TenantId, module.Name, cancellationToken);
        _permissionCatalog?.Invalidate(TenantId);
        return Ok(ToResponse(module, record ?? ModuleEnablementRecord.CreateDefault(TenantId, module.Name), hasBeenChanged: record is not null, await MissingRequiredParametersAsync(module, cancellationToken)));
    }

    /// <summary>
    /// <c>GET api/admin/modules/{name}/parameters</c>. Lists the module's declared parameters with the value in
    /// effect for the tenant (host configuration, then tenant configuration, then declared default). Secret
    /// values and secret defaults are masked as <c>****</c>. Each parameter also reports whether the host pins it
    /// (<c>isHostPinned</c>) and its type and validation metadata.
    /// </summary>
    /// <param name="name">Module name from the route (case-insensitive).</param>
    /// <param name="cancellationToken">Cancels the store calls.</param>
    /// <returns><c>200</c> with the module name, display name and parameter list; <c>404</c> when the module is
    /// not wired.</returns>
    [HttpGet("{name}/parameters")]
    public async Task<IActionResult> ListParameters(string name, CancellationToken cancellationToken)
    {
        var module = WiredModules()
            .FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (module is null)
        {
            return NotFound(new { message = $"Module '{name}' is not wired into this host." });
        }

        IReadOnlyList<ModuleConfigValue> currentValues = [];
        if (_configStore is not null)
        {
            currentValues = await _configStore.ListAsync(TenantId, module.Name, cancellationToken);
        }

        var valueByParam = currentValues.ToDictionary(v => v.ParameterName, StringComparer.OrdinalIgnoreCase);

        // Resolves the same host config > tenant config > declared default
        // precedence TenantAwareChatClientProvider/TenantAwareVectorStoreResolver
        // use at runtime, so "value" here reflects what's actually in effect
        // for this tenant — not just what happens to be stored in
        // IModuleConfigStore, which is empty for a host-pinned or read-only
        // parameter (e.g. MongoDB/Redis's connection, below) even though a
        // real value is very much active.
        var resolved = await ModuleParameterResolver.ResolveAsync(
            module, TenantId, module.Name, _configStore, _configuration, _encryptionService, cancellationToken);

        return Ok(new
        {
            module.Name,
            module.DisplayName,
            parameters = module.Parameters.Select(param =>
            {
                valueByParam.TryGetValue(param.Name, out var current);
                // P2/R?:
                // a host-pinned parameter (env var/appsettings under
                // Modules:{module}:{param}) always wins over whatever is
                // stored here; a declared IsReadOnly parameter (MongoDB/Redis
                // core-storage connections, which use an entirely separate
                // ConnectionStrings:* convention, not Modules:{module}:{param})
                // is unconditionally locked regardless of that config key —
                // surface both so the admin UI can show the field as locked
                // instead of accepting an edit that would either be silently
                // ignored at resolution time or flat-out rejected.
                var isHostPinned = param.IsReadOnly
                    || ModuleParameterResolver.IsHostPinned(module.Name, param.Name, _configuration);
                resolved.TryGetValue(param.Name, out var resolvedValue);
                return new
                {
                    param.Name,
                    param.DisplayName,
                    param.Description,
                    param.IsRequired,
                    param.IsSecret,
                    // A secret parameter's declared default is masked exactly
                    // like its resolved value, so a descriptor that (wrongly)
                    // publishes a credential as a default is never echoed.
                    DefaultValue = param.IsSecret && !string.IsNullOrEmpty(param.DefaultValue)
                        ? "****"
                        : param.DefaultValue,
                    value = resolvedValue is not null
                        ? (param.IsSecret ? "****" : resolvedValue)
                        : null,
                    updatedAt = current?.UpdatedAt,
                    updatedBy = current?.UpdatedBy,
                    isHostPinned,
                    // Additive control metadata: older clients ignore it, and a descriptor that declares none
                    // reports the type inferred from its secret flag and default (string when unsure).
                    type = ModuleParameterTypes.Resolve(param).ToString().ToLowerInvariant(),
                    // True when the descriptor declares no type: the type above is a hint and is not enforced on save.
                    typeInferred = !param.IsSecret && !ModuleParameterTypes.IsDeclared(param),
                    allowedValues = param.AllowedValues?.Select(option => new { value = option.Value, label = option.Label ?? option.Value }),
                    min = param.Min,
                    max = param.Max,
                    unit = param.Unit,
                    optionsSource = param.OptionsSource,
                    modelKind = param.ModelKind,
                    allowCustomValue = param.AllowCustomValue,
                    validationPattern = param.ValidationPattern,
                    formatHint = param.FormatHint
                };
            })
        });
    }

    /// <summary>
    /// The model list of a provider module, for a parameter that declares
    /// <see cref="ModuleParameterOptionsSources.ModelCatalog"/>. Reports <c>available: false</c> (never an error status)
    /// when the module has no catalog or cannot reach it yet, so the form degrades to free text. <c>kind</c> (one of the
    /// price-catalog kinds: <c>chat</c>, <c>embedding</c>, <c>image</c>, <c>speech</c>, <c>transcription</c>, <c>video</c>,
    /// <c>avatar</c>, <c>music</c>, <c>voice</c>, <c>other</c>) asks for one kind of model. Without it a module that has a
    /// chat client lists its chat models and a media module lists its own media models.
    /// </summary>
    [HttpGet("{name}/model-options")]
    public async Task<IActionResult> ListModelOptions(string name, [FromQuery] string? kind, CancellationToken cancellationToken)
    {
        var module = WiredModules()
            .FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (module is null)
        {
            return NotFound(new { message = $"Module '{name}' is not wired into this host." });
        }

        string? requestedKind = null;
        if (!string.IsNullOrWhiteSpace(kind))
        {
            requestedKind = kind.Trim().ToLowerInvariant();
            if (!PricingKinds.All.Contains(requestedKind))
            {
                return BadRequest(new
                {
                    message = $"Unknown model kind '{kind.Trim()}'. Use one of: {string.Join(", ", PricingKinds.All.Order(StringComparer.Ordinal))}."
                });
            }
        }

        IReadOnlyList<LariModelInfo> models = [];
        string? errorCategory = null;
        var services = HttpContext.RequestServices;
        var chatClients = services.GetService<IChatClientProvider>();
        var catalog = module.Category == ModuleCategory.ModelProvider
            ? services.GetServices<IMediaModelCatalog>()
                .FirstOrDefault(candidate => candidate.ModuleName.Equals(module.Name, StringComparison.OrdinalIgnoreCase))
            : null;
        var chatRequested = requestedKind is null or PricingKinds.Chat;
        if (module.Category == ModuleCategory.ModelProvider && chatClients is not null && catalog is null)
        {
            try
            {
                var client = await chatClients.GetClientAsync(module.Name, TenantId, cancellationToken);
                if (!chatRequested && client is ILariKindModelProvider kindProvider)
                {
                    models = await kindProvider.ListModelsAsync(requestedKind!, cancellationToken);
                }
                else if (chatRequested && client is ILariModelProvider modelProvider)
                {
                    models = await modelProvider.ListModelsAsync(cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only the category is reported, never a provider message.
                errorCategory = (ex is LariException lariError ? lariError.Category : LariErrorCategory.InternalError).ToString();
            }
        }

        var source = models.Count > 0 ? "catalog" : "none";
        if (catalog is not null)
        {
            // A media module has no chat client to ask: its adapter reads the provider's model list with the tenant's
            // own (host, tenant, default) parameters, and only when the module is enabled for the tenant, like a client.
            try
            {
                if (!(await _enablement.GetAsync(TenantId, module.Name, cancellationToken)).IsEnabled)
                {
                    throw new ModuleNotEnabledException(module.Name);
                }

                var config = await ModuleParameterResolver.ResolveAsync(
                    module, TenantId, module.Name, _configStore, _configuration, _encryptionService, cancellationToken);
                models = (await catalog.ListModelsAsync(config, requestedKind, cancellationToken))
                    .Where(model => requestedKind is null || model.Kind.Equals(requestedKind, StringComparison.Ordinal))
                    .ToList();
                source = models.Count > 0 ? "catalog" : "none";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorCategory = (ex is LariException lariError ? lariError.Category : LariErrorCategory.InternalError).ToString();
            }
        }

        if (models.Count == 0 && module.Category == ModuleCategory.ModelProvider)
        {
            // The provider cannot list its models yet (no credentials, offline): offer the models of this kind its price list
            // knows, so the form still shows real choices.
            var knownModels = await KnownProviderModels.ListModelsAsync(services, module.Name, requestedKind, cancellationToken);
            if (knownModels.Count > 0)
            {
                models = knownModels;
                source = "price-list";
            }
        }

        return Ok(new
        {
            module = module.Name,
            kind = requestedKind,
            available = models.Count > 0,
            source,
            error = errorCategory,
            models = models
                .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
                .Select(model => new
                {
                    id = model.Id,
                    name = model.Name,
                    kind = model.Kind,
                    description = model.Description,
                    contextLength = model.ContextLength,
                    lifecycle = model.Lifecycle,
                    deprecatedAt = model.DeprecatedAt,
                    retiresAt = model.RetiresAt
                })
        });
    }

    /// <summary>
    /// <c>PUT api/admin/modules/{name}/parameters/{parameterName}</c>. Stores the tenant's value for a declared
    /// parameter. Secret parameters are encrypted (when an encryption service exists) before being stored.
    /// Changing a non-secret parameter that says where a credentialed module connects additionally requires the
    /// <c>lari.secrets.manage</c> permission. A missing <c>Value</c> is stored as an empty string. When the module is enabled, its
    /// activation handlers are told the configuration changed.
    /// </summary>
    /// <param name="name">Module name from the route (case-insensitive).</param>
    /// <param name="parameterName">Declared parameter name from the route (case-insensitive).</param>
    /// <param name="request">Body with the new <c>Value</c>.</param>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>204</c> when stored; <c>400</c> when a non-secret value fails type validation; <c>403</c>
    /// (<c>permission_required</c>) for an endpoint parameter without the secrets permission; <c>404</c> for an
    /// unknown module or parameter; <c>409</c> when the parameter is read-only or pinned by host configuration;
    /// <c>501</c> when no config store is configured.</returns>
    [HttpPut("{name}/parameters/{parameterName}")]
    public async Task<IActionResult> UpdateParameter(
        string name,
        string parameterName,
        [FromBody] UpdateModuleParameterRequest request,
        CancellationToken cancellationToken)
    {
        var module = WiredModules()
            .FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (module is null)
        {
            return NotFound(new { message = $"Module '{name}' is not wired into this host." });
        }

        var definition = module.Parameters
            .FirstOrDefault(param => param.Name.Equals(parameterName, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
        {
            return NotFound(new { message = $"Module '{name}' does not declare a parameter '{parameterName}'." });
        }

        if (definition.IsReadOnly)
        {
            return Conflict(new
            {
                message = $"'{parameterName}' is managed by host configuration for module '{module.Name}' " +
                    "and cannot be edited per tenant."
            });
        }

        if (ModuleParameterResolver.IsHostPinned(module.Name, definition.Name, _configuration))
        {
            return Conflict(new
            {
                message = $"'{parameterName}' is pinned by host configuration " +
                    $"({ModuleParameterResolver.HostConfigKey(module.Name, definition.Name)}) and cannot be overridden per tenant."
            });
        }

        if (_configStore is null)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = "Module config store is not configured." });
        }

        // Where a provider that has credentials connects decides where those credentials are sent: changing it needs lari.secrets.manage too.
        if (!definition.IsSecret
            && SecretBindingGuard.IsEndpointParameter(definition)
            && SecretBindingGuard.HasCredentials(module)
            && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return AccessResponses.PermissionRequired(
                LariPermissions.SecretsManage,
                $"'{definition.Name}' says where module '{module.Name}' connects, and the module has credentials that are sent there.");
        }

        var rawValue = request.Value ?? string.Empty;
        if (!definition.IsSecret && ModuleParameterTypes.Validate(definition, rawValue) is { } validationError)
        {
            return BadRequest(new { message = validationError });
        }

        if (definition.IsSecret && _encryptionService is not null && !string.IsNullOrEmpty(rawValue))
        {
            var (encryptedValue, iv) = _encryptionService.Encrypt(rawValue);
            rawValue = iv + "." + encryptedValue;
        }

        var record = new ModuleConfigValue(
            TenantId,
            module.Name,
            definition.Name,
            rawValue,
            definition.IsSecret,
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown");

        await _configStore.UpsertAsync(record, cancellationToken);
        if (_activationService is not null
            && (module.IsCore || (await _enablement.GetAsync(TenantId, module.Name, cancellationToken)).IsEnabled))
        {
            await _activationService.NotifyConfigurationChangedAsync(TenantId, module.Name, cancellationToken);
        }

        return NoContent();
    }

    /// <summary>
    /// Reports the tenant's active VectorStorage module — the one
    /// <c>IActiveVectorStoreProvider</c> resolves at runtime — plus every
    /// wired VectorStorage module the tenant could pick instead. <c>resolved</c> is the module retrieval uses for the tenant
    /// with its <c>state</c> (<c>host_default</c>, <c>ready</c>, <c>not_configured</c> with <c>missingParameters</c>, or
    /// <c>unavailable</c>); null when the host does not resolve vector stores per tenant.
    /// </summary>
    [HttpGet("active-vector-store")]
    public async Task<IActionResult> GetActiveVectorStore(CancellationToken cancellationToken)
    {
        var candidates = WiredModules()
            .Where(module => module.Category == ModuleCategory.VectorStorage)
            .ToArray();

        string? active = null;
        if (_configStore is not null)
        {
            var config = await _configStore.GetAsync(
                TenantId, SystemModuleName, ActiveVectorStoreParameterName, cancellationToken);
            active = config?.Value;
        }

        return Ok(new
        {
            active,
            candidates = candidates.Select(module => new { module.Name, module.DisplayName }),
            resolved = await ResolveVectorStoreStateAsync(candidates, cancellationToken)
        });
    }

    // What retrieval would meet for this tenant: the module the runtime resolves (binding, stored choice, first enabled one) and
    // whether its store can be built. Null when the host does not resolve vector stores per tenant.
    private async Task<object?> ResolveVectorStoreStateAsync(ModuleDescriptor[] candidates, CancellationToken cancellationToken)
    {
        var services = HttpContext?.RequestServices;
        if (services?.GetService<IActiveVectorStoreProvider>() is not { } activeStore
            || services.GetService<IVectorStoreResolver>() is not { } resolver)
        {
            return null;
        }

        string? name = null;
        var state = "host_default";
        IReadOnlyList<string> missing = [];
        try
        {
            name = await activeStore.GetActiveVectorStoreAsync(TenantId, RetrievalCapability, cancellationToken);
            if (name is not null)
            {
                await resolver.ResolveAsync(TenantId, RetrievalCapability, cancellationToken);
                state = "ready";
            }
        }
        catch (ModuleNotConfiguredException exception)
        {
            state = "not_configured";
            missing = exception.MissingParameters;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Only the state is reported, never a provider message.
            state = "unavailable";
        }

        var module = candidates.FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return new { name, displayName = module?.DisplayName ?? name, state, missingParameters = missing };
    }

    /// <summary>
    /// Sets the tenant's active VectorStorage module. Must name a module
    /// that is both wired into this host and of category
    /// <see cref="ModuleCategory.VectorStorage"/>.
    /// </summary>
    [HttpPut("active-vector-store")]
    public async Task<IActionResult> SetActiveVectorStore(
        [FromBody] UpdateActiveVectorStoreRequest request,
        CancellationToken cancellationToken)
    {
        if (_configStore is null)
        {
            return StatusCode(
                StatusCodes.Status501NotImplemented,
                new { message = "Module config store is not configured." });
        }

        var module = WiredModules()
            .Where(candidate => candidate.Category == ModuleCategory.VectorStorage)
            .FirstOrDefault(candidate =>
                candidate.Name.Equals(request.ModuleName, StringComparison.OrdinalIgnoreCase));
        if (module is null)
        {
            return BadRequest(new
            {
                message = $"'{request.ModuleName}' is not a wired VectorStorage module."
            });
        }

        var record = new ModuleConfigValue(
            TenantId,
            SystemModuleName,
            ActiveVectorStoreParameterName,
            module.Name,
            IsSecret: false,
            DateTimeOffset.UtcNow,
            User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown");
        await _configStore.UpsertAsync(record, cancellationToken);
        return NoContent();
    }

    // Not a real module — the pseudo-module name DefaultActiveVectorStoreProvider
    // uses to key the per-tenant "active_vector_store" preference in IModuleConfigStore.
    private const string SystemModuleName = "_system";
    private const string ActiveVectorStoreParameterName = "active_vector_store";
    private const string RetrievalCapability = "retrieval";

    /// <summary>
    /// Lists the tenant's capability backend bindings plus every
    /// wired <see cref="ModuleCategory.VectorStorage"/>/<see cref="ModuleCategory.GraphStorage"/>
    /// module it could bind to. The bindings come straight from
    /// <see cref="ICapabilityBackendBindingStore"/> — the same store the
    /// active-store providers read at runtime.
    /// </summary>
    [HttpGet("backend-bindings")]
    public async Task<IActionResult> ListBackendBindings(CancellationToken cancellationToken)
    {
        if (_bindingStore is null)
        {
            return StatusCode(
                StatusCodes.Status501NotImplemented,
                new { message = "Capability backend binding store is not configured." });
        }

        var bindings = await _bindingStore.ListAsync(TenantId, cancellationToken);
        var candidates = WiredModules()
            .Where(module => BindableCategories.Contains(module.Category))
            .OrderBy(module => module.Category)
            .ThenBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .Select(module => new
            {
                category = module.Category.ToString(),
                module.Name,
                module.DisplayName
            })
            .ToArray();

        return Ok(new
        {
            bindings = bindings.Select(binding => new
            {
                category = binding.Category.ToString(),
                binding.Capability,
                binding.ModuleName,
                binding.UpdatedAt
            }),
            candidates
        });
    }

    /// <summary>
    /// Binds the tenant's (category, capability) to a module — e.g. RAG
    /// (<c>retrieval</c>) to one Qdrant cluster and Memory (<c>memory</c>) to
    /// another. The module name must be wired into this host <em>and</em> of
    /// the category in the route; an unregistered or wrong-category name is
    /// rejected with <c>400</c> (never silently stored), mirroring
    /// Distribution's <c>TargetName</c> rule.
    /// </summary>
    [HttpPut("backend-bindings/{category}/{capability}")]
    public async Task<IActionResult> SetBackendBinding(
        string category,
        string capability,
        [FromBody] UpdateBackendBindingRequest request,
        CancellationToken cancellationToken)
    {
        if (_bindingStore is null)
        {
            return StatusCode(
                StatusCodes.Status501NotImplemented,
                new { message = "Capability backend binding store is not configured." });
        }

        if (!TryParseCategory(category, out var parsedCategory))
        {
            return BadRequest(new
            {
                message = $"'{category}' is not a bindable backend category. Supported: " +
                    $"{string.Join(", ", BindableCategories.Select(c => c.ToString()))}."
            });
        }

        if (string.IsNullOrWhiteSpace(capability))
        {
            return BadRequest(new { message = "Capability is required." });
        }

        if (string.IsNullOrWhiteSpace(request.ModuleName))
        {
            return BadRequest(new { message = "ModuleName is required." });
        }

        var module = WiredModules()
            .Where(candidate => candidate.Category == parsedCategory)
            .FirstOrDefault(candidate =>
                candidate.Name.Equals(request.ModuleName, StringComparison.OrdinalIgnoreCase));
        if (module is null)
        {
            return BadRequest(new
            {
                message = $"'{request.ModuleName}' is not a wired {parsedCategory} module."
            });
        }

        await _bindingStore.UpsertAsync(
            TenantId, parsedCategory, capability.Trim(), module.Name, cancellationToken);
        return NoContent();
    }

    private static readonly IReadOnlySet<ModuleCategory> BindableCategories =
        new HashSet<ModuleCategory> { ModuleCategory.VectorStorage, ModuleCategory.GraphStorage };

    private static bool TryParseCategory(string category, out ModuleCategory parsed)
    {
        foreach (var candidate in BindableCategories)
        {
            if (candidate.ToString().Equals(category, StringComparison.OrdinalIgnoreCase))
            {
                parsed = candidate;
                return true;
            }
        }

        parsed = default;
        return false;
    }

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    private IReadOnlyList<ModuleDescriptor> WiredModules()
        => _moduleRegistry.ListRegistered()
            .OrderBy(module => module.Category)
            .ThenBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static object ToResponse(
        ModuleDescriptor module,
        ModuleEnablementRecord record,
        bool hasBeenChanged = true,
        IReadOnlyList<string>? missingRequiredParameters = null)
        => new
        {
            module.Name,
            module.DisplayName,
            module.Category,
            module.Description,
            module.RequiredCategory,
            module.IsCore,
            // For a core module: the host setting that put it there (remove it to run without the module).
            HostConfigurationKey = module.IsCore
                ? module.HostConfigurationKey ?? HostPersistence.ConfigurationKeyForModule(module.Name)
                : null,
            // Required parameters that resolve to no value for this tenant (host config, tenant config, default).
            MissingRequiredParameters = missingRequiredParameters ?? [],
            // A core module is always in effect (the host selected it and it cannot be turned off here), whatever its
            // enablement record says.
            IsEnabled = module.IsCore || record.IsEnabled,
            // Null when no administrator or seeding step ever stored a decision for this module.
            UpdatedAt = hasBeenChanged ? (DateTimeOffset?)record.UpdatedAt : null,
            UpdatedBy = hasBeenChanged ? record.UpdatedBy : null
        };
}

/// <summary>Request body of <c>PUT api/admin/modules/{name}</c>.</summary>
/// <param name="IsEnabled"><see langword="true"/> to enable the module for the tenant, <see langword="false"/> to
/// disable it (refused for core modules).</param>
public sealed record UpdateModuleEnablementRequest(bool IsEnabled);

/// <summary>Request body of <c>PUT api/admin/modules/active-vector-store</c>.</summary>
/// <param name="ModuleName">Name of a wired VectorStorage module (case-insensitive); anything else is rejected
/// with <c>400</c>.</param>
public sealed record UpdateActiveVectorStoreRequest(string ModuleName);

/// <summary>Request body of <c>PUT api/admin/modules/backend-bindings/{category}/{capability}</c>.</summary>
/// <param name="ModuleName">Name of a wired module of the category in the route (required, case-insensitive);
/// otherwise <c>400</c>.</param>
public sealed record UpdateBackendBindingRequest(string ModuleName);

/// <summary>Request body of <c>PUT api/admin/modules/{name}/parameters/{parameterName}</c>.</summary>
public sealed record UpdateModuleParameterRequest
{
    /// <summary>
    /// The new parameter value; <see langword="null"/> is stored as an empty string. For a secret parameter it is
    /// encrypted before storage.
    /// </summary>
    public string? Value { get; init; }
}

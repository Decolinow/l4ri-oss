using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// Broad classification of an optional extension package for the module
/// registry (see <see cref="ModuleDescriptor"/>).
/// </summary>
public enum ModuleCategory
{
    /// <summary>A provider of language models.</summary>
    ModelProvider,
    /// <summary>A vector database.</summary>
    VectorStorage,
    /// <summary>A database for the platform's data.</summary>
    Persistence,
    /// <summary>A cache.</summary>
    Cache,
    /// <summary>A parser of document formats.</summary>
    DocumentParsing,

    /// <summary>
    /// Graph-backed storage. No module registers
    /// this category yet; it exists so consumers like
    /// <c>CompositeMemoryService</c> can declare a graph-backed memory
    /// tier that activates automatically once one does.
    /// </summary>
    GraphStorage,

    /// <summary>
    /// <see cref="IRunEventBus"/> implementations. Split off from the generic
    /// <c>ModuleCategory.Cache</c> "redis" descriptor so a tenant/host can
    /// see and reason about the run-event bus independently of Redis's
    /// other, unrelated concerns (distributed locks, module config storage,
    /// ...) that happened to share the same descriptor before.
    /// </summary>
    EventBus,

    /// <summary>
    /// <see cref="Lari.AI.Core.Billing.Ports.IUsageAnalyticsService"/> implementations. The default
    /// (<c>UsageAnalyticsService</c>, which builds the report from the daily
    /// rollups and the store aggregations of the usage ledger) registers an
    /// always-on, informational descriptor under this category — same "core
    /// capability" precedent as the <c>"mongodb"</c> descriptor registered
    /// alongside <c>MongoFullTextMemoryBackend</c> — so a dedicated
    /// analytics module (a real OLAP/time-series store) has a real category
    /// to register into and compete with.
    /// </summary>
    Analytics,

    /// <summary>
    /// External event-streaming sinks (<c>ILariEventSink</c> —
    /// <c>Lari.AI.Data.Streaming.Kafka</c> today). A sink forwards <em>from</em> the
    /// run-event bus <em>to</em> an external system, so it has no meaning
    /// without an <see cref="EventBus"/> module enabled — see M3's
    /// <see cref="ModuleDescriptor.RequiredCategory"/>.
    /// </summary>
    Streaming,

    /// <summary>
    /// Optical Character Recognition modules (e.g. Tesseract) that extract
    /// text from images embedded in documents during the parsing pipeline.
    /// When enabled, <c>DocumentParsingProvider</c> runs OCR on every image
    /// attachment found by a parser and appends the extracted text to the
    /// document content.
    /// </summary>
    Ocr,

    /// <summary>
    /// Content-moderation, input/output validation, and safety-policy
    /// modules that inspect agent inputs and outputs before/after model
    /// invocation. A GuardRails module can reject, redact, or flag content
    /// that violates configured policies.
    /// </summary>
    GuardRails,

    /// <summary>
    /// Extensible third-party functionality modules that integrate into the
    /// agent runtime via well-defined extension points (hooks, middleware,
    /// custom tool providers) without modifying framework code.
    /// </summary>
    Plugins,

    /// <summary>
    /// Reusable prompt templates and prompt composition services. Prompt
    /// definitions are tenant-scoped data that can be referenced from agent
    /// prompts through the <c>${{prompt:key}}</c> placeholder syntax.
    /// </summary>
    Prompts,

    /// <summary>
    /// Evaluation modules for batch/online assessment of agent responses
    /// using configurable metrics, LLM-as-judge graders, and test datasets.
    /// Typically used in development/CI to validate quality before
    /// promoting agent changes to production.
    /// </summary>
    Eval,

    /// <summary>
    /// Inbound/outbound messaging channels (WhatsApp, Email, gRPC, ...) bridged
    /// into agent runs. A dedicated category so channel enablement is
    /// gated independently of the underlying provider/persistence modules.
    /// Shared contracts live in <c>Lari.AI.Channels</c>; each transport
    /// adapter (e.g. <c>Lari.AI.Channels.WhatsApp</c>) self-registers its
    /// own lower-case descriptor under this category. Publishing to public
    /// social networks is not a channel: see <see cref="Social"/>.
    /// </summary>
    Channels,

    /// <summary>
    /// Provider-agnostic object/blob storage. Shared contracts live in
    /// <c>Lari.AI.Storage</c>; each provider adapter
    /// (e.g. <c>Lari.AI.Storage.Local</c> — the default in-disk provider —
    /// and future S3/GCS/Azure adapters) self-registers a lower-case
    /// <c>storage-*</c> descriptor under this category. A dedicated category
    /// so storage-provider enablement is gated independently, and so a
    /// storage usage (e.g. channel media) resolves the provider selected by
    /// host definition (<c>Modules:storage:*</c>) and gated on UI enablement.
    /// </summary>
    Storage,

    /// <summary>
    /// Internal Core-to-module distribution transport (control plane ↔
    /// module-plane workers), letting a capability's compute run outside the
    /// process that owns the durable stores. Deliberately distinct from
    /// <see cref="Channels"/>, whose scope is bridging *external* messaging
    /// into agent runs (WhatsApp, gRPC-triggered execution) — Distribution is
    /// an internal deployment-topology concern with its own transport/proto
    /// lifecycle, never surfaced to an external caller.
    /// </summary>
    Distribution,

    /// <summary>
    /// Tenant-scoped skill catalog: named, versioned "how to do X" units an
    /// agent discovers via <c>search_skills</c> and loads via
    /// <c>read_skill</c>. Distinct from
    /// <see cref="Prompts"/> — reading a skill can expand the tool metadata
    /// sent to the model for the rest of the run, which a prompt never does.
    /// </summary>
    Skills,

    /// <summary>
    /// Publishing to public social networks and reading back publication
    /// status. Shared contracts live in <c>Lari.AI.Social</c>; each network
    /// adapter self-registers its lower-case descriptor under this category.
    /// Appended last so existing ordinals do not shift.
    /// </summary>
    Social,

    /// <summary>
    /// Exports of framework data to files outside the primary stores (today the Parquet export of the usage ledger and the
    /// daily rollups, <c>Lari.AI.Analytics.Parquet</c>). The export module self-registers its descriptor under this category
    /// and writes through the storage usage resolver. Appended last so existing ordinals do not shift.
    /// </summary>
    Export,
}

/// <summary>
/// Metadata describing one optional extension package (a chat/embedding
/// provider, a vector store, a persistence backend, etc.) wired into the
/// current process. Extension packages self-register a descriptor from
/// their own DI extension method (e.g. <c>AddOpenRouter</c>,
/// <c>AddLariQdrantVectorStore</c>) by adding it as a plain
/// <c>services.AddSingleton(descriptor)</c> call —
/// <see cref="Lari.AI.Core.Modules.Ports.IModuleRegistry"/>
/// collects every registered descriptor once the container is built.
/// </summary>
public sealed record ModuleDescriptor(
    string Name,
    ModuleCategory Category,
    string DisplayName,
    string? Description = null)
{
    /// <summary>
    /// Declared configuration parameters that a tenant must (or may) supply
    /// before the module can be used at runtime (e.g. API key, model name,
    /// base URL). Secret parameters are encrypted at rest and masked on read.
    /// </summary>
    public IReadOnlyList<ModuleParameterDefinition> Parameters { get; init; } = Array.Empty<ModuleParameterDefinition>();

    /// <summary>
    /// Persistence collections that the module requires at startup.
    /// The provisioning system creates these automatically on first boot.
    /// </summary>
    public IReadOnlyList<ModuleCollectionRequirement> Collections { get; init; } = Array.Empty<ModuleCollectionRequirement>();

    /// <summary>
    /// A category that
    /// must have at least one enabled module before this one can be
    /// enabled. Generalizes the single-category dependency pattern already
    /// used by <c>IMemoryBackend.RequiredCategory</c> instead of
    /// inventing a new mechanism — e.g. a Streaming sink forwards events
    /// <em>from</em> the run-event bus, so it declares
    /// <c>RequiredCategory = ModuleCategory.EventBus</c>. Enforcement lives
    /// in <c>ModulesAdminController.Update</c>, refusing to enable a module
    /// whose required category has no enabled module, with a clear error —
    /// not a silent no-op.
    /// </summary>
    public ModuleCategory? RequiredCategory { get; init; }

    /// <summary>
    /// C1: true for a module the framework cannot run without —
    /// today only <c>"mongodb"</c> and <c>"postgresql"</c>. Distinct from
    /// <see cref="ModuleParameterDefinition.IsReadOnly"/> (a per-parameter
    /// concern) and from <see cref="RequiredCategory"/> (a dependency on
    /// some *other* category being enabled): this flags the module's own
    /// enablement as something that must never be turned off, because
    /// nothing in <c>IModuleEnablementStore</c> actually gates core storage
    /// use — before this flag existed, a tenant "disabling" MongoDB or
    /// PostgreSQL through the admin UI silently did nothing, which is
    /// confusing UI, not a safe no-op. <c>ModulesAdminController.Update</c>
    /// rejects an attempt to disable an <c>IsCore</c> module with
    /// <c>409 Conflict</c>; enabling one is never blocked.
    /// </summary>
    public bool IsCore { get; init; }

    /// <summary>
    /// The host configuration key (for example <c>ConnectionStrings:Redis</c>) whose presence makes this module part of the
    /// host. Informational: the admin Modules page names it on an <see cref="IsCore"/> module ("configured by the host")
    /// so an operator knows which setting to remove to run without it. When null, a well-known key is looked up by module name.
    /// </summary>
    public string? HostConfigurationKey { get; init; }

    /// <summary>
    /// True when this capability can be placed on a remote module-plane
    /// worker instead of running in-process. Purely
    /// informational — it documents to the admin UI/operators that
    /// <c>Modules:{name}:Placement</c> is meaningful for this module; it does
    /// not itself change enablement/gating or wiring. Defaults to
    /// <see langword="false"/> so every existing descriptor is unaffected.
    /// </summary>
    public bool SupportsRemotePlacement { get; init; }

    /// <summary>
    /// True for a storage module that keeps its data in the memory of one process, lost on restart and not shared between
    /// replicas. When a tenant has no explicit choice, an enabled module without this flag is preferred over one with it.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool IsProcessLocal { get; init; }

    /// <summary>True for a provider of images, video or speech only: it cannot be the model an agent talks with.</summary>
    public bool IsMediaOnly { get; init; }
}

/// <summary>
/// Declares a single configuration parameter that a module exposes for
/// per-tenant override. Parameters are surfaced in the admin UI and
/// stored by <see cref="Lari.AI.Core.Modules.Ports.IModuleConfigStore"/>.
/// </summary>
public sealed record ModuleParameterDefinition(
    string Name,
    string DisplayName,
    string? Description,
    bool IsRequired,
    bool IsSecret,
    string? DefaultValue = null)
{
    /// <summary>
    /// True for a parameter that is always managed by host code, never by a
    /// tenant admin — distinct from <c>ModuleParameterResolver.IsHostPinned</c>,
    /// which only detects host-pinning when the <c>Modules:{module}:{param}</c>
    /// config key happens to be set. Core storage connections (MongoDB,
    /// Redis) are established once at host startup from a different,
    /// intentionally-separate configuration convention
    /// and shared
    /// globally across every tenant — there is no tenant-specific value for
    /// them to ever resolve to, so the admin API must refuse an edit
    /// unconditionally, not just when that unrelated config key happens to
    /// be present.
    /// </summary>
    public bool IsReadOnly { get; init; }

    /// <summary>
    /// Declares a host-only setting: a value the module reads once from host configuration (<c>Modules:{module}:{name}</c>, the
    /// environment form, or its alias) when it starts, never per tenant. It is shown in the Configure dialog with its effective
    /// value (the host value, else <paramref name="defaultValue"/>) and locked; a <c>PUT</c> answers 409. Declaring it makes the
    /// descriptor list every key the module reads, so the dialog is not empty although the module has settings.
    /// </summary>
    public static ModuleParameterDefinition HostOnly(
        string name,
        string displayName,
        string description,
        string? defaultValue,
        ModuleParameterType type = ModuleParameterType.String,
        decimal? min = null,
        decimal? max = null,
        string? unit = null)
        => new(name, displayName, description, IsRequired: false, IsSecret: type == ModuleParameterType.Secret, DefaultValue: defaultValue)
        {
            IsReadOnly = true,
            Type = type,
            Min = min,
            Max = max,
            Unit = unit
        };

    /// <summary>
    /// Declared value type that decides which control the admin UI renders and how a saved value is validated.
    /// <see langword="null"/> (the default, so existing descriptors are unchanged) lets
    /// <see cref="ModuleParameterTypes.Resolve"/> infer it from <see cref="IsSecret"/> and the declared default.
    /// </summary>
    public ModuleParameterType? Type { get; init; }

    /// <summary>The fixed choices of an <see cref="ModuleParameterType.Enum"/> parameter.</summary>
    public IReadOnlyList<ModuleParameterOption>? AllowedValues { get; init; }

    /// <summary>Lower bound (inclusive) of an <see cref="ModuleParameterType.Int"/> or <see cref="ModuleParameterType.Decimal"/> parameter.</summary>
    public decimal? Min { get; init; }

    /// <summary>Upper bound (inclusive) of an <see cref="ModuleParameterType.Int"/> or <see cref="ModuleParameterType.Decimal"/> parameter.</summary>
    public decimal? Max { get; init; }

    /// <summary>Display unit of a numeric parameter (for example <c>seconds</c>, <c>ms</c>, <c>tokens</c>).</summary>
    public string? Unit { get; init; }

    /// <summary>
    /// Names a server-side list that supplies the choices at runtime. <see cref="ModuleParameterOptionsSources.ModelCatalog"/>
    /// means the provider's own model catalog (the list the agent editor uses). A client that cannot resolve the source
    /// falls back to a free-text field with the description as hint.
    /// </summary>
    public string? OptionsSource { get; init; }

    /// <summary>
    /// The price-catalog kind of model (<c>chat</c>, <c>embedding</c>, <c>image</c>, <c>speech</c>, <c>video</c> and so on) that the
    /// model list of a <see cref="ModuleParameterOptionsSources.ModelCatalog"/> parameter should show, so a media model field lists
    /// image, speech or video models and not the module's chat models. Empty means the module's default list.
    /// </summary>
    public string? ModelKind { get; init; }

    /// <summary>
    /// True when a value outside <see cref="AllowedValues"/> or the options source is still legitimate (a gateway, or a model
    /// released after the catalog was cached). The UI then offers a custom-value entry and validation does not reject it.
    /// </summary>
    public bool AllowCustomValue { get; init; }

    /// <summary>
    /// Regular expression a value that is not one of <see cref="AllowedValues"/> must match (an API version such as
    /// <c>v23.0</c>, a date such as <c>2023-06-01</c>, a model path). It applies to a <see cref="ModuleParameterType.String"/>
    /// parameter, and to an <see cref="ModuleParameterType.Enum"/> parameter that sets <see cref="AllowCustomValue"/>.
    /// </summary>
    public string? ValidationPattern { get; init; }

    /// <summary>Short description of the format <see cref="ValidationPattern"/> accepts (for example <c>vMAJOR.MINOR</c>), shown as placeholder and in the error.</summary>
    public string? FormatHint { get; init; }

    /// <summary>
    /// True when an agent may override this parameter for its own runs (Provider settings for this agent). Defaults to
    /// <see langword="false"/>: only a model-behavior parameter (caching, thinking, output ceiling, timeout, retries) is
    /// opted in, explicitly, by the module that declares it. A secret, a read-only parameter, a URL or endpoint and a
    /// parameter without a declared type are never overridable, whatever this says (see
    /// <see cref="Lari.AI.Core.Agents.Domain.AgentProviderOptions.IsOverridable"/>).
    /// </summary>
    public bool AgentOverridable { get; init; }

    /// <summary>
    /// For an <see cref="AgentOverridable"/> numeric parameter: the agent may lower the effective (host or tenant) value but
    /// never raise it, so an agent cannot widen a limit the operator set (an output ceiling, a timeout, a retry count).
    /// Without an effective value there is no ceiling beyond <see cref="Max"/>.
    /// </summary>
    public bool AgentOverrideCeiling { get; init; }
}

/// <summary>The value type of a <see cref="ModuleParameterDefinition"/>; drives the control rendered for it.</summary>
public enum ModuleParameterType
{
    /// <summary>Free text.</summary>
    String,

    /// <summary>A credential: masked input, encrypted at rest, never returned.</summary>
    Secret,

    /// <summary>true or false, rendered as a switch.</summary>
    Bool,

    /// <summary>A whole number, rendered as a numeric input.</summary>
    Int,

    /// <summary>A decimal number, rendered as a numeric input.</summary>
    Decimal,

    /// <summary>One of <see cref="ModuleParameterDefinition.AllowedValues"/>, rendered as a select.</summary>
    Enum,

    /// <summary>An absolute http, https, ws or wss URL.</summary>
    Url,

    /// <summary>A comma-separated list, rendered as a tag input.</summary>
    List,
}

/// <summary>One selectable value of a <see cref="ModuleParameterDefinition"/>.</summary>
public sealed record ModuleParameterOption(string Value, string? Label = null);

/// <summary>Well-known <see cref="ModuleParameterDefinition.OptionsSource"/> values.</summary>
public static class ModuleParameterOptionsSources
{
    /// <summary>The model list of the provider module the parameter belongs to.</summary>
    public const string ModelCatalog = "model-catalog";
}

/// <summary>
/// Describes a single persistence collection that a module requires at
/// startup. Used by the provisioning system to create collections and
/// their indexes automatically.
/// </summary>
public sealed record ModuleCollectionRequirement(
    string CollectionName,
    IReadOnlyList<ModuleIndexRequirement> Indexes,
    string? DatabaseName = null);

/// <summary>
/// Describes a single index — possibly compound — to be created on a
/// collection as part of module startup provisioning.
/// </summary>
public sealed record ModuleIndexRequirement(
    IReadOnlyList<ModuleIndexField> Fields,
    bool IsUnique = false,
    // Sparse indexes ignore documents that omit their indexed fields.
    bool IsSparse = false)
{
    /// <summary>Single-field index shorthand.</summary>
    public ModuleIndexRequirement(
        string fieldName,
        bool isUnique = false,
        bool isDescending = false,
        bool isSparse = false)
        : this([new ModuleIndexField(fieldName, isDescending)], isUnique, isSparse)
    {
    }
}

/// <summary>One field within a (possibly compound) <see cref="ModuleIndexRequirement"/>.</summary>
public sealed record ModuleIndexField(string FieldName, bool IsDescending = false);

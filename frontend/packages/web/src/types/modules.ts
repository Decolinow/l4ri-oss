export type ModuleCategory =
  | 'ModelProvider'
  | 'VectorStorage'
  | 'Persistence'
  | 'Cache'
  | 'DocumentParsing'
  | 'GraphStorage'
  | 'EventBus'
  | 'Analytics'
  | 'Streaming'
  | 'Ocr'
  | 'GuardRails'
  | 'Plugins'
  | 'Eval'
  | 'Channels'
  | 'Storage'
  | 'Distribution'
  | 'Social'
  | 'Prompts'
  | 'Skills'
  | 'Export';

export interface ModuleStatus {
  name: string;
  displayName: string;
  category: ModuleCategory;
  description: string | null;
  // A category that must have at least one enabled
  // module before this one can be enabled (e.g. Kafka requires EventBus).
  // null when the module has no such requirement.
  requiredCategory: ModuleCategory | null;
  // True for a module the framework cannot run without
  // (e.g. MongoDB, PostgreSQL) — the API rejects disabling it with 409, so
  // the UI must not offer a toggle that would only fail.
  isCore: boolean;
  // For a core module: the host setting that put it there (for example ConnectionStrings:Mongo); removing it from the
  // host configuration is the way to run without the module. Absent from an older API.
  hostConfigurationKey?: string | null;
  // Required parameters with no value for this tenant (host config, tenant config or default): the module needs
  // configuration before it works. Absent from an older API.
  missingRequiredParameters?: string[];
  isEnabled: boolean;
  // null when no administrator or seeding step ever stored a decision for the module.
  updatedAt: string | null;
  updatedBy: string | null;
}

export type HostPersistenceBackend = 'memory' | 'mongodb' | 'postgresql' | 'custom';

// GET /api/admin/modules/persistence: the backend that holds the host's core state, derived server-side from the
// registered stores.
export interface HostPersistence {
  backend: HostPersistenceBackend;
  displayName: string;
  // false when the state is lost on restart (in memory).
  isDurable: boolean;
  // The host setting that selects the backend, when known.
  configurationKey: string | null;
  storeType: string | null;
  // Which areas of the host's state the backend keeps durably and which stay in process memory (older APIs omit it).
  coverage?: { durable: string[]; inMemory: string[] } | null;
}

export interface ModuleParameterDefinition {
  name: string;
  displayName: string;
  description: string | null;
  isRequired: boolean;
  isSecret: boolean;
  defaultValue: string | null;
  // "value" is the resolved value in effect for this tenant (host config >
  // tenant config > default), masked as "****" when isSecret — not just the
  // raw tenant-stored value, so a host-pinned/read-only parameter (which
  // never has a tenant-stored row) still shows what's actually active.
  value: string | null;
  updatedAt: string | null;
  updatedBy: string | null;
  // True when editing is refused (409) — either the module declares this
  // parameter IsReadOnly (core storage like MongoDB/Redis, managed by host
  // code, never per-tenant), or a Modules:{module}:{param} host config key
  // is set. The UI must not offer an editable field in either case.
  isHostPinned: boolean;
  // Control metadata. All optional: an older API omits them and the parameter
  // is then rendered as before (free text, number for known numeric names).
  type?: ModuleParameterType;
  // True when the descriptor declares no type: `type` is then a hint and is not enforced on save.
  typeInferred?: boolean;
  allowedValues?: ModuleParameterOption[] | null;
  min?: number | null;
  max?: number | null;
  unit?: string | null;
  // 'model-catalog' means the choices come from the provider's model list
  // (GET /api/admin/modules/{name}/model-options).
  optionsSource?: string | null;
  // The price-catalog kind of model the list should show (image, speech, video, embedding ...); absent means the module's default list.
  modelKind?: string | null;
  // A value outside the offered choices is still legitimate.
  allowCustomValue?: boolean;
  // Format of a value outside the choices (an ECMAScript-compatible regular expression) and a short description of it.
  validationPattern?: string | null;
  formatHint?: string | null;
}

export type ModuleParameterType = 'string' | 'secret' | 'bool' | 'int' | 'decimal' | 'enum' | 'url' | 'list';

export interface ModuleParameterOption {
  value: string;
  label: string;
}

export interface ModuleModelOption {
  id: string;
  name: string;
  description?: string | null;
  contextLength?: number | null;
  lifecycle?: string | null;
  deprecatedAt?: string | null;
  retiresAt?: string | null;
}

export interface ModuleModelOptionsResponse {
  module: string;
  // False when the module has no model list or cannot reach it yet.
  available: boolean;
  error: string | null;
  models: ModuleModelOption[];
}

export interface ModuleParametersResponse {
  name: string;
  displayName: string;
  parameters: ModuleParameterDefinition[];
}

export interface ActiveVectorStoreCandidate {
  name: string;
  displayName: string;
}

export interface ActiveVectorStoreResponse {
  active: string | null;
  candidates: ActiveVectorStoreCandidate[];
  // The store retrieval uses for the tenant and whether it can be used. Null or absent when the host or an older API
  // does not say.
  resolved?: {
    name: string | null;
    displayName: string | null;
    state: 'host_default' | 'ready' | 'not_configured' | 'unavailable';
    missingParameters: string[];
  } | null;
}

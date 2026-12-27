import type { HostPersistenceBackend } from './modules';

// GET /api/admin/system/status: the state of the install in one call. `host` holds the install-wide fields and is null
// (hostWithheld) for an administrator without the platform permission lari.platform.view. Severities are decided on the server
// from the thresholds in `host.thresholds`; the screen only maps them to a colour.

/** ok, amber, red, or unknown (not measured yet, or not monitored). */
export type StatusSeverity = 'ok' | 'amber' | 'red' | 'unknown';

export interface SystemStatusAttention {
  severity: 'critical' | 'warning';
  code: string;
  title: string;
  detail: string;
  /** A hint such as `modules`, `modules?category=ModelProvider` or `storage`; any other value renders no button. */
  link: string | null;
}

export type SystemStatusHealthState = 'healthy' | 'degraded' | 'unhealthy' | 'unknown';

/** One row of the health table: the last background probe of one dependency of this API process. */
export interface SystemStatusHealthItem {
  name: string;
  displayName: string;
  state: SystemStatusHealthState;
  severity: StatusSeverity;
  latencyMs: number | null;
  /** The last time this API process saw the dependency healthy; it restarts with the process. */
  lastHealthyAt: string | null;
  lastCheckedAt: string | null;
  detail: string | null;
}

export interface SystemStatusHealth {
  probesRunEverySeconds: number;
  lastHealthyIsSinceProcessStart: boolean;
  items: SystemStatusHealthItem[];
}

export interface SystemStatusThresholds {
  latencyAmberMs: number;
  volumeFreeAmberPercent: number;
  volumeFreeRedPercent: number;
  redisMemoryAmberPercent: number;
  backupAmberHours: number;
  backupRedHours: number;
}

/** Work that waits for a human, in the tenant of the caller. */
export interface SystemStatusApprovals {
  pendingApprovals: number;
  backgroundPending: number;
  backgroundApproved: number;
  backgroundRunning: number;
}

/** The last run of one scheduled job in the tenant; the duration is null while it runs. */
export interface SystemStatusScheduledTrigger {
  name: string;
  lastStartedAt: string;
  lastDurationSeconds: number | null;
  outcome: string;
  error: string | null;
}

/** One retention setting in force; `seconds` is null for a setting that is off. */
export interface SystemStatusRetentionRow {
  key: string;
  label: string;
  seconds: number | null;
  /** The configuration key that sets it. */
  source: string;
}

/** The limits in force. A duration of 0 seconds means no limit. */
export interface SystemStatusLimits {
  rateLimitingEnabled: boolean;
  runsPermitPerMinute: number;
  authPermitPerMinute: number;
  maxIterations: number;
  maxToolCalls: number;
  maxDelegationDepth: number;
  maxParallelToolCalls: number;
  maxExecutionDurationSeconds: number;
  maxIndividualToolDurationSeconds: number;
  modelStreamIdleTimeoutSeconds: number;
}

export interface SystemStatusExtraction {
  batchSize: number;
  maxEntitiesPerChunk: number;
  minChunkCharacters: number;
  minMentions: number;
}

export interface SystemStatusBackup {
  monitored: boolean;
  lastBackupAt: string | null;
  ageHours: number | null;
  fileCount: number;
  severity: StatusSeverity;
}

export interface SystemStatusAccessCache {
  mode: string;
  circuit: string;
  feed: string;
  l1Entries: number;
  strict: boolean;
  note?: string | null;
}

export interface SystemStatusHost {
  persistence: { backend: HostPersistenceBackend; displayName: string; isDurable: boolean };
  entityExtractionEnabled: boolean;
  telemetry: {
    enabled: boolean;
    otlpConfigured: boolean;
    otlpHost: string | null;
    scrapeEnabled: boolean;
    lokiConfigured: boolean;
    lokiHost: string | null;
  };
  storageProvider: string;
  mcp: { allowedHostCount: number; allowedHosts: string[]; /** The operator switch for OAuth sign-in of remote MCP servers; absent on an older host. */ oauthEnabled?: boolean };
  build: { version: string; startedAt: string | null };
  /** How access (profiles and permissions) is cached on the host; absent on an older host. */
  accessCache?: SystemStatusAccessCache | null;
  /** Each of these is null when its part could not be collected: see `unavailable` on the report. */
  health: SystemStatusHealth | null;
  thresholds: SystemStatusThresholds | null;
  retention: SystemStatusRetentionRow[] | null;
  limits: SystemStatusLimits | null;
  extraction: SystemStatusExtraction | null;
  backup: SystemStatusBackup | null;
}

/** A part of the answer that could not be collected, and why, in one line. */
export interface SystemStatusUnavailable {
  key: string;
  reason: string;
}

export interface SystemStatusReport {
  generatedAt: string;
  attention: SystemStatusAttention[];
  providers: {
    registered: number;
    enabled: number;
    configured: number;
    enabledWithoutConfiguration: number;
    defaultAgentProvider: string | null;
    defaultAgentProviderName: string | null;
    defaultAgentModel: string | null;
  };
  vectorStore: { active: string | null; available: string[] };
  graphStore: { active: string | null; available: string[] };
  budgets: { active: number; breached: number } | null;
  approvals: SystemStatusApprovals | null;
  host: SystemStatusHost | null;
  scheduledTriggers?: SystemStatusScheduledTrigger[] | null;
  hostWithheld: boolean;
  unavailable: SystemStatusUnavailable[];
}

// GET /api/admin/system/storage: the storage figures of the install, cached on the server for ten minutes. `tenant` is for every
// administrator; `host` needs the platform permission lari.platform.view and is null (hostWithheld) without it. Every card is generic
// (state, severity, totals, an optional limit and tables), so a new source needs no change here.

/** The state of a storage card: ok, partial (only the install-wide part failed), unavailable or notConfigured. */
export type StorageSourceState = 'ok' | 'partial' | 'unavailable' | 'notConfigured';

export type StorageUnit = 'count' | 'bytes' | 'percent';

export interface StorageMetric {
  key: string;
  label: string;
  value: number;
  unit: StorageUnit;
}

/** A figure against its maximum (Redis memory, a volume). */
export interface StorageLimit {
  label: string;
  used: number;
  max: number;
  unit: StorageUnit;
}

export interface StorageColumn {
  key: string;
  label: string;
  unit: StorageUnit | null;
}

export type StorageCellValue = string | number | boolean | null;

export interface StorageTable {
  key: string;
  title: string;
  columns: StorageColumn[];
  rows: Array<Record<string, StorageCellValue>>;
  /** True when the source stopped at a cap: the figures are lower bounds. */
  truncated: boolean;
}

export interface StorageSourceCard {
  key: string;
  displayName: string;
  state: StorageSourceState;
  severity: StatusSeverity;
  durationMs: number;
  note: string | null;
  totals: StorageMetric[];
  limit: StorageLimit | null;
  tables: StorageTable[];
}

export interface StoragePart {
  sources: StorageSourceCard[];
}

export interface StorageStatusReport {
  /** When the older of the parts was collected. */
  asOf: string;
  cacheSeconds: number;
  /** The Refresh button is disabled until this time (a refresh is accepted once a minute). */
  refreshAllowedAt: string;
  tenant: StoragePart;
  host: StoragePart | null;
  hostWithheld: boolean;
}


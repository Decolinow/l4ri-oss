/** `GET /api/admin/analytics/usage/rollups`: the state of the daily rollups of the tenant. */
export interface UsageRollupStatus {
  /** `Billing:Analytics:Rollups:Enabled`: the job runs and the report reads rolled days. */
  enabled: boolean;
  /** False on a host without MongoDB or PostgreSQL: every read is raw. */
  storeAvailable: boolean;
  lastPassAt: string | null;
  lastVerificationAt: string | null;
  rolledDays: number;
  /** Rolled days marked for a rebuild; the report reads them from the raw rows meanwhile. */
  dirtyDays: number;
  oldestRolledDay: string | null;
  newestRolledDay: string | null;
  /** Days before it have no raw rows any more (raw-row retention). */
  rawPurgedBefore: string | null;
  /** `Billing:Analytics:Retention:RawDays`; 0 is off. */
  retentionRawDays: number;
  /** Ledger rows parked on this instance because the store was down. */
  outboxPending: number;
}

/** `POST /api/admin/analytics/usage/reprice`. */
export interface UsageRepriceResult {
  rows: number;
  changed: number;
  skipped: number;
  unavailable: number;
  daysMarked: number;
  dryRun: boolean;
}

/** `POST /api/admin/analytics/usage/rollups/recompute`. */
export interface UsageRecomputeResult {
  markedDays: number;
}

/** `GET /api/admin/analytics/usage/export/status`. */
export interface UsageExportStatus {
  lastRunAt: string | null;
  lastSuccessAt: string | null;
  lastError: string | null;
  filesWritten: number;
  rowsWritten: number;
  /** `Billing:Export:Enabled`. */
  enabled: boolean;
  /** Whether this tenant enabled the `usage-export-parquet` module. */
  moduleEnabled: boolean;
  datasets: string[];
  nextRunAt: string | null;
}

/** `POST /api/admin/analytics/usage/export`. */
export interface UsageExportRunResult {
  daysExported: number;
  filesWritten: number;
  rowsWritten: number;
  errors: string[];
}

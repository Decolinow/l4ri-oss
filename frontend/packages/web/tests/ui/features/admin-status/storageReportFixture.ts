import type { StorageStatusReport } from '../../../../dist/types/index.js';

/** A full answer of GET /api/admin/system/storage for a caller with the platform permission. */
export const storageReport: StorageStatusReport = {
  asOf: '2026-11-26T10:05:00Z',
  cacheSeconds: 600,
  refreshAllowedAt: '2026-11-26T10:05:00Z',
  tenant: {
    sources: [
      {
        key: 'mongodb',
        displayName: 'MongoDB',
        state: 'ok',
        severity: 'ok',
        durationMs: 41,
        note: null,
        totals: [
          { key: 'ledgerRows', label: 'Usage ledger rows', value: 18234, unit: 'count' },
          { key: 'runsRows', label: 'Runs', value: 412, unit: 'count' },
        ],
        limit: null,
        tables: [
          {
            key: 'growthPerDay',
            title: 'Rows per day (last 14 days)',
            truncated: false,
            columns: [
              { key: 'day', label: 'Day', unit: null },
              { key: 'ledger', label: 'Usage ledger rows', unit: 'count' },
            ],
            rows: [
              { day: '2026-11-25', ledger: 1311 },
              { day: '2026-11-26', ledger: 87 },
            ],
          },
        ],
      },
      {
        key: 'rag',
        displayName: 'RAG collections',
        state: 'ok',
        severity: 'ok',
        durationMs: 12,
        note: null,
        totals: [{ key: 'points', label: 'Vector points', value: 5, unit: 'count' }],
        limit: null,
        tables: [],
      },
    ],
  },
  host: {
    sources: [
      {
        key: 'mongodb',
        displayName: 'MongoDB',
        state: 'ok',
        severity: 'ok',
        durationMs: 30,
        note: null,
        totals: [{ key: 'dataSize', label: 'Data size', value: 1572864, unit: 'bytes' }],
        limit: null,
        tables: [],
      },
      {
        key: 'redis',
        displayName: 'Redis',
        state: 'ok',
        severity: 'amber',
        durationMs: 4,
        note: null,
        totals: [{ key: 'keys', label: 'Keys', value: 15, unit: 'count' }],
        limit: { label: 'Memory against maxmemory', used: 54525952, max: 67108864, unit: 'bytes' },
        tables: [],
      },
      {
        key: 'qdrant',
        displayName: 'Qdrant',
        state: 'unavailable',
        severity: 'red',
        durationMs: 10000,
        note: 'The statistics did not answer in time.',
        totals: [],
        limit: null,
        tables: [],
      },
      {
        key: 'object-storage',
        displayName: 'Object storage',
        state: 'ok',
        severity: 'ok',
        durationMs: 20,
        note: 'Objects are reported per provider, not per usage.',
        totals: [],
        limit: null,
        tables: [
          {
            key: 'providers',
            title: 'Providers',
            truncated: true,
            columns: [
              { key: 'provider', label: 'Provider', unit: null },
              { key: 'files', label: 'Files', unit: 'count' },
              { key: 'bytes', label: 'Size', unit: 'bytes' },
              { key: 'status', label: 'Listing', unit: null },
            ],
            rows: [{ provider: 'storage-s3', files: 100000, bytes: 2147483648, status: 'truncated' }],
          },
        ],
      },
    ],
  },
  hostWithheld: false,
};

/** The answer for a caller without the platform permission: the host part is withheld. */
export const withheldStorageReport: StorageStatusReport = {
  ...storageReport,
  host: null,
  hostWithheld: true,
};

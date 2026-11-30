import type { SystemStatusReport } from '../../../../dist/types/index.js';

/** A full answer of GET /api/admin/system/status for a caller with the platform permission. */
export const statusReport: SystemStatusReport = {
  generatedAt: '2026-11-26T10:00:00Z',
  attention: [
    { severity: 'critical', code: 'persistence-in-memory', title: 'Persistence is in memory', detail: 'Data is lost on restart.', link: null },
    { severity: 'warning', code: 'provider-needs-configuration', title: 'OpenRouter is enabled without ApiKey', detail: 'Fill the key.', link: 'modules?category=ModelProvider' },
  ],
  providers: {
    registered: 4,
    enabled: 2,
    configured: 1,
    enabledWithoutConfiguration: 1,
    defaultAgentProvider: 'anthropic',
    defaultAgentProviderName: 'Anthropic',
    defaultAgentModel: 'claude-x',
  },
  vectorStore: { active: 'qdrant', available: ['qdrant'] },
  graphStore: { active: 'neo4j', available: ['neo4j'] },
  budgets: { active: 3, breached: 1 },
  approvals: { pendingApprovals: 2, backgroundPending: 1, backgroundApproved: 3, backgroundRunning: 4 },
  host: {
    persistence: { backend: 'memory', displayName: 'In memory', isDurable: false },
    entityExtractionEnabled: true,
    telemetry: { enabled: true, otlpConfigured: true, otlpHost: 'alloy.internal', scrapeEnabled: true, lokiConfigured: false, lokiHost: null },
    storageProvider: 'storage-local',
    mcp: { allowedHostCount: 2, allowedHosts: ['a.example.com', 'b.example.com'] },
    build: { version: '1.2.3', startedAt: '2026-11-26T08:00:00Z' },
    health: {
      probesRunEverySeconds: 15,
      lastHealthyIsSinceProcessStart: true,
      items: [
        { name: 'qdrant', displayName: 'Qdrant', state: 'healthy', severity: 'ok', latencyMs: 12, lastHealthyAt: '2026-11-26T09:59:50Z', lastCheckedAt: '2026-11-26T09:59:50Z', detail: 'v1.20.2' },
        { name: 'neo4j', displayName: 'Neo4j', state: 'healthy', severity: 'amber', latencyMs: 900, lastHealthyAt: '2026-11-26T09:59:50Z', lastCheckedAt: '2026-11-26T09:59:50Z', detail: null },
        { name: 'redis', displayName: 'Redis', state: 'unhealthy', severity: 'red', latencyMs: 3000, lastHealthyAt: null, lastCheckedAt: '2026-11-26T09:59:50Z', detail: 'Redis did not answer in time' },
        { name: 'loki', displayName: 'Loki', state: 'unknown', severity: 'unknown', latencyMs: null, lastHealthyAt: null, lastCheckedAt: null, detail: null },
      ],
    },
    thresholds: {
      latencyAmberMs: 500,
      volumeFreeAmberPercent: 15,
      volumeFreeRedPercent: 5,
      redisMemoryAmberPercent: 80,
      backupAmberHours: 24,
      backupRedHours: 168,
    },
    retention: [
      { key: 'upload-files', label: 'Uploaded agent files', seconds: 86400, source: 'Runtime:Tools:UploadRetentionHours' },
      { key: 'large-input', label: 'Saved long chat messages', seconds: 2592000, source: 'Lari:Chat:LargeInputRetention' },
      { key: 'run-steps', label: 'Completed run-step records', seconds: null, source: 'Runs:StepStore:RetentionDays (CleanupEnabled)' },
    ],
    limits: {
      rateLimitingEnabled: true,
      runsPermitPerMinute: 30,
      authPermitPerMinute: 10,
      maxIterations: 40,
      maxToolCalls: 200,
      maxDelegationDepth: 3,
      maxParallelToolCalls: 4,
      maxExecutionDurationSeconds: 1800,
      maxIndividualToolDurationSeconds: 0,
      modelStreamIdleTimeoutSeconds: 120,
    },
    extraction: { batchSize: 4, maxEntitiesPerChunk: 8, minChunkCharacters: 80, minMentions: 2 },
    backup: { monitored: true, lastBackupAt: '2026-11-26T03:17:02Z', ageHours: 6.7, fileCount: 7, severity: 'ok' },
  },
  hostWithheld: false,
  unavailable: [],
};

/** The answer for a caller without the platform permission: the host part is withheld. */
export const withheldStatusReport: SystemStatusReport = {
  ...statusReport,
  attention: [],
  host: null,
  hostWithheld: true,
};

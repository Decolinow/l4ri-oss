/** The API reads and writes the risk as its name; it refuses a number. */
export enum ToolRisk {
  ReadOnly = 'ReadOnly',
  Write = 'Write',
  Destructive = 'Destructive',
  Privileged = 'Privileged',
}

export interface SystemSettings {
  tenantId: string;
  selfRegistrationEnabled: boolean;
  passwordRegistrationEnabled: boolean;
  googleAuthenticationEnabled: boolean;
  gitHubAuthenticationEnabled: boolean;
  /** The access profiles a new registration receives (replaces defaultRoles and defaultPermissions). */
  defaultProfileIds: string[];
  defaultAgentId: string | null;
  defaultAgentName?: string | null;
  defaultAgentDisplayName?: string | null;
  updatedAt: string;
  googleConfigured: boolean;
  gitHubConfigured: boolean;
  contextSettings?: DefaultAgentContextSettings;
  presentation?: TenantPresentationSettings;
}

/** Tenant locale, default currency and time zone, as read and written by the admin API. */
export interface TenantPresentationSettings {
  locale: string;
  currency: string | null;
  timeZone: string;
}

/** How an attached image reaches the agent. */
export type ImageInputMode = 'Native' | 'DescribeOnAttach' | 'ToolOnly';

/** Tenant image input mode and vision model, as read and written by the admin API. */
export interface TenantImageInputSettings {
  mode: ImageInputMode;
  visionClientName?: string | null;
  visionModelId?: string | null;
}

export interface DefaultAgentContextSettings {
  enabled: boolean;
  includeRoutingCatalog: boolean;
  includeRagCollections: boolean;
  includeWorkspaceInventory: boolean;
  includeRetrievalGuidance: boolean;
}

export enum AgentKind {
  Custom = 'Custom',
  Module = 'Module',
  BuiltInDefaultOrchestrator = 'BuiltInDefaultOrchestrator',
}

export enum AgentDelegationMode {
  Explicit = 'Explicit',
  AllVisibleAgents = 'AllVisibleAgents',
  FirstLevelAgents = 'FirstLevelAgents',
}

export interface AdminTenant {
  id: string;
  displayName: string;
  status: 'Active' | 'Suspended';
  isFirst: boolean;
  createdAt: string;
  updatedAt: string;
  /** Active members of the tenant. Absent when the host predates the member count. */
  userCount?: number;
  /** The pseudonym logs and spans carry as tenant_hash (absent on a host that predates it). */
  tenantHash?: string;
}

export type AgentExecutionKind = 'lari' | 'claude-code' | 'codex' | 'opencode';

export interface AgentExecutionConnection {
  id: string;
  provider: string;
  revision: string;
  models: { id: string; name: string }[];
}

/** A CLI execution profile the tenant may select. Credentials and executables are never exposed. */
export interface AgentExecutionProfile {
  executionKind: Exclude<AgentExecutionKind, 'lari'>;
  profileId: string;
  revision: string;
  connections: AgentExecutionConnection[];
}

/** The JSON Schema a model-loop agent's final answer must follow, as returned by `GET /api/admin/agents`. */
export interface AdminAgentResponseSchema {
  name: string;
  schema: Record<string, unknown>;
  strict: boolean;
}

export type AgentOrigin = 'host' | 'tenant';

export interface AdminAgentOutcome {
  criteria: { name: string; description?: string }[];
  maxAttempts: number;
  passScore: number;
  minCriterionScore?: number;
  chatClientName?: string | null;
  modelId?: string | null;
  maxCostUsd?: number | null;
}

export interface AdminAgent {
  id: string;
  versionId: string;
  name: string;
  description: string;
  systemPrompt: string;
  executionKind?: AgentExecutionKind;
  executionProfileId?: string | null;
  providerConnectionId?: string | null;
  chatClientName: string;
  modelId: string;
  temperature: number | null;
  topP: number | null;
  topK: number | null;
  maxOutputTokens: number | null;
  /** Most model iterations one run may use; null uses the host's limit, which is `defaultMaxIterations`. */
  maxIterations?: number | null;
  maxToolCalls?: number | null;
  /** The agent's own run limits; null inherits the organization's. */
  maxRunSeconds?: number | null;
  maxToolSeconds?: number | null;
  /** Channels the agent does not serve (web, whatsapp, alexa, api); absent or empty serves them all. */
  disabledChannels?: string[];
  replyLanguage?: string;
  toolLimits?: { toolName: string; maxCalls: number | null; timeoutSeconds: number | null }[];
  maxRunCostUsd?: number | null;
  maxDelegationDepth?: number | null;
  defaultMaxIterations?: number;
  isEnabled: boolean;
  toolNames: string[];
  hooks?: AdminAgentHook[];
  /** `null` for a free-text agent (and for CLI agents). */
  responseSchema?: AdminAgentResponseSchema | null;
  /** `None`, `Low`, `Medium`, `High` or `ExtraHigh`; null or absent when the agent sends no reasoning request. */
  reasoningEffort?: string | null;
  /** `None`, `Summary` or `Full`; null or absent when not set. */
  reasoningOutput?: string | null;
  /** `None`, `Date` or `DateTime`: what the agent is told about the current moment on each turn. */
  timeContext?: string;
  /** The model may run code on the provider's servers, so tool data leaves the installation; off by default. */
  allowCodeExecution?: boolean;
  /** Token budget of one run the model is told about; null when the agent sets none. */
  taskBudgetTokens?: number | null;
  /** Rubric the final answer is reviewed against until it passes; null when off. */
  outcome?: AdminAgentOutcome | null;
  /** The agent may hand tasks to copies of itself. */
  allowSelfDelegation?: boolean;
  /** Models a copy may run on; empty offers no model choice. */
  selfDelegationModels?: string[];
  allowDelegationContinuation?: boolean;
  allowProblemReports?: boolean;
  allowPlans?: boolean;
  /** `Deferred` or `PermittedOnly`; null follows the server's setting. */
  toolExposureMode?: string | null;
  /** Reserve models tried in order when the main model is unavailable, rate limited or out of quota; empty or absent when the fallback is off. */
  fallbackModels?: AdminFallbackModel[];
  /** Provider settings of this agent only (module parameter name to value); empty when the agent sets none. */
  providerOptions?: Record<string, string> | null;
  skillBindings?: AdminAgentSkillBinding[];
  delegationTargetIds: string[];
  parentAgentIds?: string[];
  childAgentIds?: string[];
  isFirstLevel?: boolean;
  isDelegationOnly?: boolean;
  hierarchyRole?: 'RootOrchestrator' | 'FirstLevel' | 'Intermediate' | 'DelegationOnly' | string;
  kind?: AgentKind;
  delegationMode?: AgentDelegationMode;
  ownerModule?: string | null;
  autoDelegateToAllAgents?: boolean;
  knowledgeBases: string[];
  tags: string[];
  tenantId: string;
  createdAt: string;
  isShared: boolean;
  /** `host`: defined by the host (code or configuration), shared by every tenant; `tenant`: owned by this tenant. */
  origin?: AgentOrigin;
  hasModuleDefault?: boolean;
  /** A host agent with a tenant override, or a module agent that differs from its module default. */
  isCustomized?: boolean;
  /** API names of the fields that differ from what the host (or the module) defines, in editor order. */
  customizedFields?: string[];
  /** What the host (or the module default) gives each customized field, in the shape of this response. */
  hostDefault?: Record<string, unknown>;
  ragPolicyId?: string | null;
  memoryPolicyId?: string | null;
  risk: ToolRisk;
  requiresApproval: boolean;
  requiredRoles: string[];
  requiredProfiles: string[];
}

export type AgentHookActionType = 'ExecuteTool' | 'BashCommand' | 'Script';

/** A hook of an agent as returned by `GET /api/admin/agents`. `target` is a tool name or a host command id. */
export interface AdminAgentHook {
  name: string;
  eventType: string;
  actionType: AgentHookActionType;
  target: string;
  isEnabled: boolean;
  condition?: string | null;
  arguments?: Record<string, unknown> | null;
}

/** `GET /api/admin/hook-commands`: command ids only, never command text. */
export interface HookCommandsInfo {
  allowed: boolean;
  commands: { id: string }[];
}

export interface AdminAgentSkillBinding {
  skillKey: string;
  isEnabled: boolean;
  toolOverride?: string[] | null;
  /** Active from the first turn of every run, with no `read_skill` round. Sent back unchanged by the agent editor. */
  preActivated?: boolean;
}

/** One reserve model of an agent. A blank `chatClientName` keeps the agent's own provider. */
export interface AdminFallbackModel {
  modelId: string;
  chatClientName: string;
}

export interface AgentProviderModel {
  id: string;
  name: string;
  description?: string | null;
  contextLength?: number | null;
  supportedParameters: string[];
  /** Capability flags the provider catalog declares, for example `effort.high` or `thinking.disabled`. */
  capabilities?: Record<string, boolean> | null;
  /** List price in US dollars per million tokens; null or absent when the price catalog does not know the model. */
  inputPricePerMillion?: number | null;
  outputPricePerMillion?: number | null;
}

export interface AgentProvider {
  name: string;
  /** The model the provider module is configured with (or declares as its default), preselected for a new agent. */
  defaultModelId?: string | null;
  models: AgentProviderModel[];
}

/**
 * One setting an agent may override for its provider (`GET /api/admin/agent-providers/{name}/options`). It carries the
 * typed control metadata of a module parameter plus the provider's effective value, which the agent value overrides.
 */
export interface AgentProviderOption {
  name: string;
  displayName: string;
  description?: string | null;
  type: 'string' | 'bool' | 'int' | 'decimal' | 'enum' | 'list';
  allowedValues?: { value: string; label: string }[] | null;
  min?: number | null;
  max?: number | null;
  unit?: string | null;
  optionsSource?: string | null;
  allowCustomValue?: boolean;
  validationPattern?: string | null;
  formatHint?: string | null;
  /** The agent may lower the operator's value, never raise it. */
  isCeiling: boolean;
  /** The value an operator set (host or tenant configuration) that a ceiling setting cannot exceed; null when none is set. */
  limit?: string | null;
  /** Fixed by host configuration: shown, not editable per agent. */
  isHostPinned: boolean;
  /** The provider's effective value for this tenant; null when unset. */
  providerValue: string | null;
}

export interface AgentProviderOptionsResponse {
  provider: string;
  available: boolean;
  options: AgentProviderOption[];
}

export interface AdminTool {
  name: string;
  displayName?: string;
  ownerModule?: string | null;
  source?: 'Local' | 'Api' | 'Mcp';
  description: string;
  risk: ToolRisk;
  requiresApproval: boolean;
  requiredRoles: string[];
  requiredPermissions: string[];
}

export type BudgetLimitType = 'Currency' | 'Tokens';
export type BudgetPeriod = 'Daily' | 'Weekly' | 'Monthly' | 'Lifetime';

export interface AdminBudget {
  id: string;
  tenantId: string;
  userId?: string | null;
  limitType: BudgetLimitType;
  limit: number;
  period: BudgetPeriod;
  alertThreshold: number;
  isActive: boolean;
  currency: string;
  agentId?: string | null;
  maxTokensPerConversation?: number | null;
  maxTokensPerEmbedding?: number | null;
  maxTokensTotal?: number | null;
}

export interface BudgetStatus {
  budget: AdminBudget;
  currentUsage: number;
  isExceeded: boolean;
  remaining: number;
  usagePercentage: number;
}

export type BudgetScope = 'Tenant' | 'User' | 'Agent';

export interface BudgetProgress {
  budgetId: string;
  scope: BudgetScope;
  userId?: string | null;
  agentId?: string | null;
  limitType: BudgetLimitType;
  limit: number;
  currentSpend: number;
  remaining: number;
  usagePercentage: number;
  period: BudgetPeriod;
  periodLabel: string;
  isBreached: boolean;
  isApproaching: boolean;
  currency: string;
  /** The user id (User scope) or agent id (Agent scope) the budget is scoped to; null for a tenant budget. */
  scopeTarget?: string | null;
  /**
   * Token budgets: the estimated size of the cheapest call that could still be made in this scope, computed from the definitions of the
   * agents in scope (system prompt, tool schemas, a configured typical history and user turn, the output cap). An estimate; null when no
   * agent in scope has one.
   */
  estimatedNextCallTokens?: number | null;
  /** Token budgets: the estimate of the largest agent in scope. */
  largestAgentEstimateTokens?: number | null;
  /** Agents in the scope of this budget that have an estimate (enabled agents that run on Lari). */
  agentsInScope?: number;
  /** Agents in scope whose own estimate is larger than what the budget has left after the held amount. */
  agentsBlockedCount?: number;
  /** Currency budgets: the estimated cost of the cheapest call that could still be made, when the model has a price in the budget's currency. */
  estimatedNextCallUsd?: number | null;
  /** Token budgets: tokens held by model calls in flight on every replica. */
  heldTokens?: number;
  /** The next model call of this scope would be refused before it is sent (used up, or even the smallest estimate does not fit). */
  wouldBlockNextCall?: boolean;
  blockingReason?: string | null;
}

export interface BudgetProgressReport {
  generatedAtUtc: string;
  budgets: BudgetProgress[];
}

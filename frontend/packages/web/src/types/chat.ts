export enum AgentRunEventType {
  RunCreated = 'RunCreated',
  RunStarted = 'RunStarted',
  AgentStarted = 'AgentStarted',
  ContextAssemblyStarted = 'ContextAssemblyStarted',
  RetrievalCompleted = 'RetrievalCompleted',
  ModelRequestStarted = 'ModelRequestStarted',
  OutputDeltaProduced = 'OutputDeltaProduced',
  ReasoningDeltaProduced = 'ReasoningDeltaProduced',
  ToolCallRequested = 'ToolCallRequested',
  ApprovalRequested = 'ApprovalRequested',
  ToolCallStarted = 'ToolCallStarted',
  ToolCallProgressed = 'ToolCallProgressed',
  ToolCallCompleted = 'ToolCallCompleted',
  DelegationStarted = 'DelegationStarted',
  DelegationCompleted = 'DelegationCompleted',
  UsageRecorded = 'UsageRecorded',
  ArtifactProduced = 'ArtifactProduced',
  RunCompleted = 'RunCompleted',
  RunFailed = 'RunFailed',
  RunCancelled = 'RunCancelled',
  ToolAuthorizationDenied = 'ToolAuthorizationDenied',
  BudgetExceeded = 'BudgetExceeded',
  BudgetAlert = 'BudgetAlert',
  ContextCompacted = 'ContextCompacted',
  ContextLimitExceeded = 'ContextLimitExceeded',
  SkillActivated = 'SkillActivated',
  SkillSearchPerformed = 'SkillSearchPerformed',
  DomainStageCompleted = 'DomainStageCompleted',
  CitationsRecorded = 'CitationsRecorded',
  AttachmentsStaged = 'AttachmentsStaged',
  BackgroundActionRequested = 'BackgroundActionRequested',
  BackgroundActionApproved = 'BackgroundActionApproved',
  BackgroundActionRejected = 'BackgroundActionRejected',
  BackgroundActionStarted = 'BackgroundActionStarted',
  BackgroundActionSucceeded = 'BackgroundActionSucceeded',
  BackgroundActionFailed = 'BackgroundActionFailed',
  BackgroundActionCancelled = 'BackgroundActionCancelled',
  BackgroundActionExpired = 'BackgroundActionExpired',
  HookStarted = 'HookStarted',
  HookCompleted = 'HookCompleted',
  HookFailed = 'HookFailed',
  // A person approved or rejected a tool call the run was waiting on (data: toolCallId, decision, decidedBy, reason).
  ApprovalDecided = 'ApprovalDecided',
  SkillRestored = 'SkillRestored',
}

export enum AgentRunState {
  None = 0,
  Queued = 1,
  Running = 2,
  AwaitingApproval = 3,
  AwaitingSubAgent = 4,
  Completed = 5,
  Failed = 6,
  Cancelled = 7,
  TimedOut = 8
}

export interface FileContent {
  fileName: string;
  content?: string;
  fileId?: string;
  sizeBytes?: number;
  lineCount?: number;
  contentType?: string;
  metadata?: Record<string, string>;
}

export interface CreateRunRequest {
  agentName?: string;
  useDefaultAgent?: boolean;
  input: string;
  sessionId?: string | null;
  fileContents?: FileContent[];
}

/** Which provider and model the chat uses for the default agent: `pinned` by the host, `automatic` (the first configured provider) or `none`. */
export interface ChatAgentResolvedProvider {
  source: 'pinned' | 'automatic' | 'none';
  provider: string | null;
  displayName: string | null;
  model: string | null;
}

export interface ChatAgent {
  id: string;
  name: string;
  description: string;
  isDefault: boolean;
  resolvedProvider?: ChatAgentResolvedProvider | null;
}

export interface CreateRunResult {
  /** What the host did with a message that was too long for the model; null when the text went to the agent as typed. */
  largeInput?: LargeInputRunInfo | null;
  /** The host's `Lari:Chat:InlineInputCharacters`: the length past which a message is saved as a file. */
  inlineInputCharacters?: number;
  runId: string;
  sessionId: string;
}

export type ConnectionStatus = 'disconnected' | 'connecting' | 'connected' | 'reconnecting';

export interface ChatSession {
  id: string;
  title: string;
  createdAt: string;
  agentName?: string | null;
  defaultAgentId?: string | { value: string } | null;
}

export interface RagSource {
  documentId: string;
  fileName: string;
  score: number;
  contentSnippet: string;
}

export interface ToolCall {
  id: string;
  /** The runtime call id. `id` may be namespaced for a delegated run. */
  toolCallId?: string;
  toolName: string;
  /** Optional tool-authored, user-facing label template for this invocation. */
  annotation?: string;
  /**
   * The label the server rendered from the call's arguments (capped, single line). Absent when a placeholder had no value
   * (for example a call that failed argument validation): the screen then falls back to the tool name instead of showing a
   * half-filled label.
   */
  annotationText?: string;
  arguments: string;
  sequence: number;
  status: 'executing' | 'completed' | 'failed' | 'pending_approval';
  result?: string;
  runId?: string;
  agentName?: string;
}

export interface ChatTimelineItem {
  id: string;
  kind: 'activity' | 'content' | 'tool' | 'thinking' | 'delegation';
  sequence: number;
  content?: string;
  toolCallId?: string;
  runId?: string;
  agentName?: string;
  /** `cancelled` is a run the person stopped: it is not a failure and is never shown as one. */
  status?: 'running' | 'completed' | 'failed' | 'cancelled';
  /** Only meaningful on a `kind: 'delegation'` item: the delegated agent's own timeline, nested instead of flattened into its parent's. */
  children?: ChatTimelineItem[];
}

/** What the chat knows about a message that was saved as a file: from the history, or worked out from the text just sent. */
export interface LargeInputSummary {
  /** Present when the host saved the message; the full text can then be read from the session. */
  fileId?: string;
  fileName?: string;
  characters: number;
  lines: number;
  approxTokens: number;
  /** `File`, `PreviewOnly` (the agent had no file tool), `CliAttachment`, or `Expired` (the saved file was removed by the retention). */
  delivery?: string;
  /** True when the saved file is gone: only the preview is left. */
  expired?: boolean;
  /** True when `content` of the message already is the full text (a message just sent), so nothing has to be read from the session. */
  local?: boolean;
}

/** What the host reports in the create-run response about a message it saved as a file. */
export interface LargeInputRunInfo {
  delivery: string;
  fileId: string;
  fileName: string;
  characters: number;
  lines: number;
  approxTokens: number;
  previewCharacters: number;
}

export interface ChatMessage {
  id: string;
  role: 'user' | 'assistant' | 'system';
  content: string;
  createdAt?: string;
  attachments?: FileContent[];
  /**
   * Set on a user message that was too long for the model and was saved as a file. From the history the `content` is then only
   * the preview and the full text is read from the session on demand.
   */
  largeInput?: LargeInputSummary;
  toolCalls?: ToolCall[];
  timeline?: ChatTimelineItem[];
  runId?: string;
  /** Set when the run behind this assistant message ended in a failure the user can retry. */
  status?: 'failed';
  /** Reader-facing reason shown with a failed run. */
  failureReason?: string;
  /** Agent identity captured from the run event stream for history-safe labels. */
  agentName?: string;
  ragSources?: RagSource[];
}

export interface AgentRunEvent {
  /** Immutable backend identity. Used for replay-safe deduplication. */
  eventId?: string;
  type: AgentRunEventType;
  message: string;
  timestamp: string;
  sequence: number;
  runId: string;
  // Present on delegated (sub-agent) runs: rootRunId identifies the
  // top-level run, parentRunId the immediate caller. Absent on root runs.
  rootRunId?: string;
  parentRunId?: string;
  // When a child event is projected onto the root stream, this identifies
  // the original child run so the UI can keep its output under that agent.
  sourceRunId?: string;
  agentName?: string;
  tenantId: string;
  /** The chat session this run belongs to, when it has one. See AgentRunEvent.SessionId (backend). */
  sessionId?: string;
  data?: any;
}

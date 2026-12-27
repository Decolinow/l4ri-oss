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
  // The tool of a running background action reported how far it is (data: actionId, toolName, percent, message).
  BackgroundActionProgress = 'BackgroundActionProgress',
  HookStarted = 'HookStarted',
  HookCompleted = 'HookCompleted',
  HookFailed = 'HookFailed',
  // A person approved or rejected a tool call the run was waiting on (data: toolCallId, decision, decidedBy, reason).
  ApprovalDecided = 'ApprovalDecided',
  SkillRestored = 'SkillRestored',
  // The run paused to ask the person (data: toolCallId, questions, expiresAt).
  UserQuestionAsked = 'UserQuestionAsked',
  // The question was answered, dismissed or expired (data: toolCallId, status); the answer text is not on the event.
  UserQuestionAnswered = 'UserQuestionAnswered',
  // A tool generated media (data: kind, provider, modelId, estimatedCost, currency).
  GenerationRecorded = 'GenerationRecorded',
  OutputCheckStarted = 'OutputCheckStarted',
  // The answer was scored against the agent's rubric (data: attempt, maxAttempts, passed, score, criteria, stopped).
  OutcomeEvaluated = 'OutcomeEvaluated',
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

/** A picture attached to a message: stored by the host (`POST /api/lari/media/uploads`) and sent by its id, never as bytes. */
export interface ChatImageAttachment {
  mediaId: string;
  fileName: string;
  contentType: string;
  sizeBytes: number;
  width: number;
  height: number;
  /** A local object URL of the chosen file, for the thumbnail; absent for a picture that came from the history. */
  previewUrl?: string;
}

export interface CreateRunRequest {
  agentName?: string;
  useDefaultAgent?: boolean;
  input: string;
  sessionId?: string | null;
  /** True when the screen can show a question and send the answer; without it the agent is not offered the tool. */
  allowsUserQuestions?: boolean;
  fileContents?: FileContent[];
  /** Ids of pictures already uploaded to the host; each must be the caller's and not expired. */
  mediaIds?: string[];
  /** 1 when the text came from audio: the server then never takes it as an approval. */
  inputOrigin?: number;
  voiceAudioId?: string;
  /** The declined call this message asks to change; the server composes what the model is told about it. */
  adjusts?: { runId: string; toolCallId: string };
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
  pinnedAt?: string | null;
  archivedAt?: string | null;
}

/** One value an approval would change. */
export interface ApprovalChange {
  field: string;
  before?: string | null;
  after?: string | null;
}

/** A knowledge base document an answer retrieved passages from. */
export interface RagSource {
  documentId: string;
  title: string;
}

export interface ApprovalRequirement {
  title: string;
  notice?: string | null;
  fields: Array<{
    name: string;
    label: string;
    /** `Items`: the person may drop items of the argument called `name`; the value lists the dropped indexes. */
    type: 'Boolean' | 'Choice' | 'Items';
    required: boolean;
    options?: Array<{ value: string; label: string }>;
  }>;
}

/** The statements made with an approval, keyed by field name; a checkbox is `"true"` or `"false"`. */
export type ApprovalValues = Record<string, string>;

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
  /** The one-line summary of the arguments the runtime sends next to them; the fallback when `arguments` is empty. */
  argumentsSummary?: string;
  /** The arguments that differ from the request a typed change replaced; only set on the replacing request. */
  changedArguments?: string[];
  /** The assistant that delegated to the one that asks, when they differ; set for the card drawn at message level. */
  delegatedBy?: string;
  /** True when the runtime cut a value of the arguments to fit. */
  argumentsTruncated?: boolean;
  /** Paths of the cut values (`sections[2].instruction`). */
  argumentsTruncatedFields?: string[];
  sequence: number;
  /** `rejected`: the person refused it. `cancelled`: its run ended without it being decided or run. Neither is a failure. */
  status: 'executing' | 'completed' | 'failed' | 'pending_approval' | 'rejected' | 'cancelled';
  /** Statements the person must make to approve this call; absent for a plain yes or no. */
  approvalRequirement?: ApprovalRequirement;
  /** What the call changes in the stored record, as the server read it. */
  changes?: ApprovalChange[];
  /** What the call would make or acts on, as the server read it for the person of the run. */
  preview?: import('../features/approvals/approvalsApi').ApprovalPreview | null;
  /** The server previews this tool but could not show it to this person. */
  previewUnavailable?: boolean;
  /** True when the request of the run came from audio: only the buttons approve. */
  fromVoice?: boolean;
  /** False when the person who asked may not approve it (separation of duties); absent means they may. */
  requesterMayApprove?: boolean;
  result?: string;
  runId?: string;
  agentName?: string;
}

export type MediaKind = 'image' | 'video' | 'audio' | 'file';

/** `available` can be read; `expired` passed its retention; `deleted` was removed early (or is not the caller's). */
export type MediaState = 'available' | 'expired' | 'deleted';

/**
 * A reference to a file the user media store holds (never the bytes). Persisted by the host in the message metadata
 * (`mediaParts`) and mapped to a `media` timeline item by `reconstructHistory`.
 */
export interface MediaPart {
  mediaId: string;
  kind: MediaKind;
  contentType: string;
  sizeBytes: number;
  fileName?: string;
  width?: number;
  height?: number;
  durationSeconds?: number;
  /** The cover frame of a video, itself a stored image. */
  posterMediaId?: string;
  /** The captions of a video, a stored WebVTT file. */
  captionsMediaId?: string;
  /** BCP 47 language of the captions (`pt-BR`). */
  captionsLanguage?: string;
  /** ISO 8601 instant after which the file cannot be read. */
  expiresAt: string;
  state: MediaState;
}

/**
 * Where a background job is. `waiting_approval` and `queued` come before the tool runs; `rejected`, `cancelled` and `expired` are the
 * ends where it never ran; `succeeded` and `failed` are the ends of a run.
 */
export type BackgroundJobState =
  | 'waiting_approval'
  | 'queued'
  | 'running'
  | 'succeeded'
  | 'failed'
  | 'rejected'
  | 'cancelled'
  | 'expired';

/** What the chat knows about one background action of the run, built from its `BackgroundAction*` run events. */
export interface BackgroundJob {
  actionId: string;
  toolName?: string;
  state: BackgroundJobState;
  /** 0 to 100, only when the tool reported it. */
  percent?: number;
  /** The step the tool says it is on. */
  message?: string;
  /** Why it failed, was refused or was cancelled. */
  reason?: string;
}

export interface UserQuestionOption {
  label: string;
  description?: string;
  /** Plain text shown beside the options in a fixed-width font. */
  preview?: string;
}

export interface UserQuestion {
  header: string;
  question: string;
  multiSelect: boolean;
  options: UserQuestionOption[];
}

/** The answer to one question, in question order: offered labels, a free text, or both when several may be chosen. */
export interface UserQuestionAnswer {
  selected: string[];
  other?: string | null;
}

/** `closed` is a run that ended while the question was still waiting. */
export type UserQuestionStatus = 'pending' | 'answered' | 'dismissed' | 'expired' | 'closed';

/** One `ask_user_question` call of a run, built from its run events. */
export interface UserQuestionState {
  /** The runtime call id, used by the answer and dismiss routes. */
  toolCallId: string;
  /** The run that asked, which is a child run when a delegated agent asked. */
  runId: string;
  agentName?: string;
  questions: UserQuestion[];
  /** ISO 8601 instant after which the question is no longer answerable. */
  expiresAt?: string;
  /** Position of the question in the root event stream, where following the run resumes from. */
  askedSequence: number;
  status: UserQuestionStatus;
  answers?: UserQuestionAnswer[];
}

export interface ChatTimelineItem {
  id: string;
  /** A `notice` is a short line from the runtime about the conversation itself, not part of the answer. */
  kind: 'activity' | 'content' | 'tool' | 'thinking' | 'delegation' | 'media' | 'job' | 'question' | 'notice';
  /** Only meaningful on a `kind: 'media'` item. */
  media?: MediaPart;
  sequence: number;
  content?: string;
  toolCallId?: string;
  runId?: string;
  agentName?: string;
  /** `cancelled` is a run the person stopped: it is not a failure and is never shown as one. */
  status?: 'running' | 'completed' | 'failed' | 'cancelled' | 'rejected';
  /** Only meaningful on a `kind: 'delegation'` item: the delegated agent's own timeline, nested instead of flattened into its parent's. */
  children?: ChatTimelineItem[];
  /** Only meaningful on a `kind: 'job'` item: the background action this card follows. */
  job?: BackgroundJob;
  /** Only meaningful on a `kind: 'question'` item: what the run asked the person. */
  question?: UserQuestionState;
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
  /** Set on a message a host module published into the conversation: the job id it answers. */
  correlationId?: string;
  role: 'user' | 'assistant' | 'system';
  content: string;
  createdAt?: string;
  attachments?: FileContent[];
  /** Pictures sent with this message; kept so a retry sends the same ids. */
  images?: ChatImageAttachment[];
  /** Set on a user message whose text came from audio. */
  voice?: { origin?: number; audioMediaId?: string; localUrl?: string };
  /**
   * Set on a user message that was too long for the model and was saved as a file. From the history the `content` is then only
   * the preview and the full text is read from the session on demand.
   */
  largeInput?: LargeInputSummary;
  toolCalls?: ToolCall[];
  timeline?: ChatTimelineItem[];
  runId?: string;
  /** How the person rated the answer of this run. */
  feedback?: 'up' | 'down' | null;
  /** Set when the run behind this assistant message ended in a failure the user can retry. */
  status?: 'failed';
  /** The model stopped at its output or context limit, so the answer of the run is incomplete. */
  cutOff?: boolean;
  /** An agent this answer delegated to was cut off at its length limit. */
  delegateCutOff?: boolean;
  /** Reader-facing reason shown with a failed run. */
  failureReason?: string;
  /** The run failed at a spending ceiling of the brand, which asking again does not change. */
  spendCeilingReached?: boolean;
  /** A user message that reads like an approval: it cancelled the waiting request instead. */
  declinedRequest?: boolean;
  /** A typed change that could not be applied to the request it was about. */
  adjustmentFailed?: boolean;
  /** What "Redo the request" sends after a failed change: the request as it was first made. */
  redoText?: string;
  /** The run stopped part-way and the text shown so far was saved, so the person can ask the model to continue it. */
  canContinue?: boolean;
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
  /** The classified cause of a failed run. */
  error?: { kind: string; retryable: boolean };
  /** Why the model stopped answering (`stop`, `length`, ...), on usage and terminal events. */
  finishReason?: string;
}

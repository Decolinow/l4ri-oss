using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Channels.WhatsApp.Configuration;

/// <summary>
/// Host-level configuration for the WhatsApp adapter. All values come from
/// <c>Modules:whatsapp:*</c> configuration (or the WHATSAPP_* environment
/// fallbacks); secrets are the Meta App Secret, the webhook verify token,
/// and the Graph API access token.
/// </summary>
public sealed class WhatsAppOptions
{
    /// <summary>Conventional options name (<c>WhatsApp</c>). <c>AddWhatsApp</c> does not bind this section; it reads <c>Modules:whatsapp:*</c> with <c>WHATSAPP_*</c> environment fallbacks.</summary>
    public const string SectionName = "WhatsApp";

    /// <summary>
    /// <c>Modules:whatsapp:Mode</c> for the host's tenant while it saved no configuration. Null: <see cref="WhatsAppMode.Meta"/>
    /// when a phone number id is configured, else <see cref="WhatsAppMode.Off"/>.
    /// </summary>
    public WhatsAppMode? Mode { get; set; }

    /// <summary>
    /// Meta Graph API version segment, e.g. <c>v27.0</c> or <c>27.0</c>. Must be updated as
    /// Meta deprecates versions — never hardcoded in the API client. The client refuses any value that is not
    /// <c>v{major}.{minor}</c> (it is placed in the request path) before it sends a request.
    /// </summary>
    public string GraphApiVersion { get; set; } = "v27.0";

    /// <summary>
    /// Graph API base address (default <c>https://graph.facebook.com/</c>). A proxy, regional endpoint or local fake
    /// goes here. The address must pass the endpoint policy (<see cref="WhatsAppHostPolicy"/>): https and an allowed
    /// host, or a loopback address when the operator opted in. A rejected address fails start-up validation and the
    /// access token is never sent to it.
    /// </summary>
    public string GraphApiBaseUrl { get; set; } = WhatsAppGraphEndpoint.DefaultBaseUrl;

    /// <summary>
    /// Timeout, in seconds, of one Graph API request (default 15, maximum 300). Raise it for large media.
    /// </summary>
    public int RequestTimeoutSeconds { get; set; } = WhatsAppGraphEndpoint.DefaultTimeoutSeconds;

    /// <summary>
    /// Secret token the webhook verification request must echo
    /// (<c>hub.verify_token</c>). Chosen by the host, not the Graph API
    /// access token.
    /// </summary>
    public string? VerifyToken { get; set; }

    /// <summary>Meta app secret used to validate <c>X-Hub-Signature-256</c>.</summary>
    public string? AppSecret { get; set; }

    /// <summary>Graph API access token for outbound messages and media.</summary>
    public string? AccessToken { get; set; }

    /// <summary>WhatsApp Business Account ID (webhook entry id).</summary>
    public string? WabaId { get; set; }

    /// <summary>Business phone number ID used for outbound messages.</summary>
    public string? PhoneNumberId { get; set; }

    /// <summary>
    /// Agent executed by the worker for inbound conversations (the router
    /// agent). Required for the worker pipeline; messages are held in the
    /// inbox (retried) until the host configures it.
    /// </summary>
    public Guid? RouterAgentId { get; set; }

    /// <summary>
    /// Tenant mapped from <c>phone_number_id</c> by the in-memory
    /// conversation resolver. A durable resolver replaces this with a real
    /// transport-scoped mapping.
    /// </summary>
    public string TenantId { get; set; } = "default";

    /// <summary>
    /// Inbound messages whose text matches one of these commands (case- and
    /// whitespace-insensitive, whole message) request a human handoff for the
    /// conversation instead of running the agent.
    /// </summary>
    public string[] HandoffCommands { get; set; } = ["agente", "atendente", "falar com humano"];


    /// <summary>Delivery attempts before an outbox entry is dead-lettered.</summary>
    public int MaxOutboxAttempts { get; set; } = 5;

    /// <summary>Failed inbox payloads are retried up to this many attempts.</summary>
    public int InboxMaxAttempts { get; set; } = 3;

    /// <summary>Inbox payloads processed per worker cycle.</summary>
    public int InboxBatchSize { get; set; } = 10;

    /// <summary>Outbox entries dispatched per worker cycle.</summary>
    public int OutboxBatchSize { get; set; } = 10;

    /// <summary>Re-check interval for entries held outside the 24-hour window.</summary>
    public TimeSpan HoldRetryDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Idle interval between worker cycles.</summary>
    public TimeSpan WorkerPollingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Per-conversation aggregation window: messages whose
    /// latest occurrence is still inside this window are held in the inbox
    /// (deferred) so a burst of quick messages triggers a single
    /// <see cref="Lari.AI.Core.Runs.Domain.AgentRun"/> instead of one run per message.
    /// </summary>
    public TimeSpan DebounceWindow { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Wall-clock ceiling for one agent run executed by the worker. When exceeded, the worker enqueues
    /// <see cref="AgentTimeoutMessage"/> instead of sending partial output.
    /// </summary>
    public TimeSpan AgentRunTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Fallback sent when a run exceeds <see cref="AgentRunTimeout"/>.
    /// </summary>
    public string AgentTimeoutMessage { get; set; } =
        "O agente não respondeu a tempo. Por favor, tente novamente em instantes.";

    /// <summary>
    /// Fallback sent when a run fails (RunFailed/RunCancelled, denied,
    /// budget exceeded or context limit exceeded) or when a tool call errors
    /// without producing output.
    /// </summary>
    public string AgentFailureMessage { get; set; } =
        "Não consegui processar sua solicitação no momento. Por favor, tente novamente.";

    /// <summary>
    /// Where the console is opened from a phone, put before a console path an answer links to. Empty: the answer only names the screen.
    /// </summary>
    public string? ConsoleBaseUrl { get; set; }

    /// <summary>
    /// Sent when a run requests human approval before continuing.
    /// </summary>
    public string ApprovalRequiredMessage { get; set; } =
        "Sua solicitação requer aprovação de um atendente humano e será tratada em breve.";

    /// <summary>
    /// Lets the agent ask the contact a question with <c>ask_user_question</c>: the options are sent numbered and the next message of the
    /// same contact answers. Off by default; it needs a run store that records answers.
    /// </summary>
    public bool UserQuestionsEnabled { get; set; }

    /// <summary>Closing line of a question with one choice.</summary>
    public string UserQuestionChoiceHint { get; set; } = "Responda com o número da opção ou escreva sua resposta.";

    /// <summary>Closing line of a question that takes several choices.</summary>
    public string UserQuestionMultiChoiceHint { get; set; } = "Responda com um ou mais números (ex.: 1, 3) ou escreva sua resposta.";

    /// <summary>Closing line of a message with several questions.</summary>
    public string UserQuestionLinesHint { get; set; } = "Responda com uma linha para cada pergunta, na ordem: o número da opção ou sua resposta.";

    /// <summary>
    /// Maximum size, in bytes, of an inbound webhook body. Larger bodies are
    /// rejected with <c>413 Payload Too Large</c> before signature validation
    /// or persistence.
    /// </summary>
    public int MaxInboundPayloadBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// Language code used for template messages when the outbound message does
    /// not carry one. Must match an approved version of
    /// the template.
    /// </summary>
    public string DefaultTemplateLanguage { get; set; } = "pt_BR";

    /// <summary>
    /// Largest inbound media file, in bytes, the worker downloads. Larger files keep their transport <c>media_id</c> and are
    /// skipped. Meta's Cloud API supports media up to 100 MB.
    /// </summary>
    public long MaxMediaSizeBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Persistence backend for the inbox/outbox/processed-event stores: <c>memory</c> (default, process-local, lost on restart) or
    /// <c>blob</c> (durable via <c>IStorageUsageResolver</c> usage
    /// <c>channel-store</c> ).
    /// </summary>
    public WhatsAppStoreMode StoreMode { get; set; } = WhatsAppStoreMode.Memory;
}

/// <summary>Persistence backend for the WhatsApp channel stores.</summary>
public enum WhatsAppStoreMode
{
    /// <summary>Process-local, non-durable.</summary>
    Memory,

    /// <summary>Durable, backed by <c>IObjectStorage</c> via <c>IStorageUsageResolver</c>.</summary>
    Blob,
}

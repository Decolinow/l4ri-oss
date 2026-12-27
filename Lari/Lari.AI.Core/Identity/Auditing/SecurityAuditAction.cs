namespace Lari.AI.Core.Identity.Auditing;

/// <summary>What a security audit entry records: sign-in and second-factor events, tenant and access administration, tool approvals and the administrative actions that touch other users data. An entry never carries a secret.</summary>
public enum SecurityAuditAction
{
    /// <summary>A password sign-in verified the password (a second factor may still follow).</summary>
    LoginSucceeded,
    /// <summary>A sign-in was refused: unknown identifier, wrong password or inactive account.</summary>
    LoginFailed,
    /// <summary>Too many failed sign-ins locked the identifier for a while.</summary>
    AccountLockedOut,
    /// <summary>A user started enrolling an authenticator app.</summary>
    MfaEnrollmentStarted,
    /// <summary>The second factor was activated after a valid code.</summary>
    MfaEnabled,
    /// <summary>The second factor was turned off.</summary>
    MfaDisabled,
    /// <summary>A second-factor challenge was answered correctly and a session was issued.</summary>
    MfaChallengeSucceeded,
    /// <summary>A second-factor code was wrong.</summary>
    MfaChallengeFailed,
    /// <summary>A recovery code was used instead of an authenticator code.</summary>
    MfaRecoveryCodeUsed,
    /// <summary>An external identity was linked to an account.</summary>
    ExternalLoginLinked,
    /// <summary>A tenant was created.</summary>
    TenantCreated,
    /// <summary>A tenant was suspended.</summary>
    TenantSuspended,
    /// <summary>A tenant was deleted.</summary>
    TenantDeleted,
    /// <summary>A user switched the active tenant.</summary>
    TenantSwitched,
    /// <summary>The operating mode of a tenant changed.</summary>
    TenantModeChanged,
    /// <summary>The access of a user to a tenant changed.</summary>
    TenantAccessChanged,
    /// <summary>A run started through the gRPC channel completed.</summary>
    ExecutionSucceeded,
    /// <summary>A run started through the gRPC channel failed.</summary>
    ExecutionFailed,
    /// <summary>A run started through the gRPC channel stopped at an approval request and is not complete.</summary>
    ExecutionIncomplete,
    /// <summary>A call from the control plane to a remote module worker succeeded.</summary>
    ModuleInvocationSucceeded,
    /// <summary>A call to a remote module worker failed, or one made to this process was refused.</summary>
    ModuleInvocationFailed,
    /// <summary>A query that a module worker sent to the control plane was answered.</summary>
    ControlPlaneQuerySucceeded,
    /// <summary>A query that a module worker sent to the control plane was refused or failed.</summary>
    ControlPlaneQueryFailed,
    /// <summary>A person approved a tool call that a run was waiting on.</summary>
    ToolApprovalGranted,
    /// <summary>A person rejected a tool call that a run was waiting on.</summary>
    ToolApprovalRejected,
    /// <summary>A stored integration credential was moved to the current protection format.</summary>
    IntegrationCredentialMigrated,
    /// <summary>Moving a stored integration credential failed; the credential is unchanged.</summary>
    IntegrationCredentialMigrationFailed,
    /// <summary>A tenant price override was set.</summary>
    PricingOverrideSet,
    /// <summary>A tenant price override was removed.</summary>
    PricingOverrideRemoved,

    /// <summary>A background tool call was recorded (<c>Identifier</c> is the action id). Background action entries are separate from <see cref="ToolApprovalGranted"/> so the approvals history keeps listing inline decisions only.</summary>
    BackgroundActionRequested,
    /// <summary>A human approved a background action.</summary>
    BackgroundActionApproved,
    /// <summary>A human rejected a background action.</summary>
    BackgroundActionRejected,
    /// <summary>A background action was cancelled before it started.</summary>
    BackgroundActionCancelled,
    /// <summary>A background action expired without a decision.</summary>
    BackgroundActionExpired,
    /// <summary>A background action finished successfully.</summary>
    BackgroundActionSucceeded,
    /// <summary>A background action ended in failure.</summary>
    BackgroundActionFailed,

    /// <summary>An administrator customized a host-defined agent for the tenant (<c>Identifier</c> is the agent name; the detail lists the changed fields).</summary>
    AgentOverrideSet,

    /// <summary>An administrator reset a customized host-defined agent to the host definition.</summary>
    AgentOverrideReset,

    /// <summary>An administrator repriced the token rows of the usage ledger in an interval (<c>Identifier</c> is <c>usage-reprice</c>; the detail is JSON with the interval and the counts).</summary>
    UsageRepriced,

    /// <summary>An administrator marked the usage rollups of an interval to be rebuilt (<c>Identifier</c> is <c>usage-recompute</c>; the detail is JSON with the interval and the marked days).</summary>
    UsageRecomputed,

    /// <summary>An administrator started the Parquet export of the usage data by hand (<c>Identifier</c> is <c>usage-export</c>; the detail is JSON with the datasets, the interval, the force flag and the counts written).</summary>
    UsageExportRun,

    /// <summary>An administrator listed the runs of the tenant across users (<c>GET /api/admin/runs</c>; <c>Identifier</c> is <c>runs-history</c>; the detail is JSON with the filters that were set and how many runs were returned, never the runs).</summary>
    RunHistoryListed,

    /// <summary>An administrator confirmed the review step and the browser was sent to the authorization server of an MCP server (<c>Identifier</c> is the server id; the detail names the server, the issuer host and the scopes, never a URL query).</summary>
    McpOAuthAuthorizationStarted,

    /// <summary>The authorization of an MCP server completed and a token is stored.</summary>
    McpOAuthConnected,

    /// <summary>The authorization of an MCP server failed (denied, expired attempt, rejected code exchange).</summary>
    McpOAuthAuthorizationFailed,

    /// <summary>A connected MCP server can no longer be used until an administrator authorizes it again (refresh refused, insufficient scope). A routine refresh is a metric, not an entry.</summary>
    McpOAuthReauthorizationRequired,

    /// <summary>An administrator, or a delete or reconfiguration of the server, removed the OAuth connection of an MCP server.</summary>
    McpOAuthDisconnected,

    /// <summary>A client was registered dynamically (RFC 7591) with the authorization server of an MCP server.</summary>
    McpOAuthClientRegistered,

    /// <summary>A user changed their own password (<c>Identifier</c> is the user id; the detail says that the other sessions were revoked, never the password).</summary>
    PasswordChanged,

    /// <summary>A user's attempt to change their own password was refused (wrong current password or policy); the detail says which, never a password.</summary>
    PasswordChangeFailed,

    /// <summary>A user changed their own display name (the detail holds the previous and the new name).</summary>
    ProfileUpdated,

    /// <summary>An access profile was created or cloned (<c>Identifier</c> is the profile id; the detail is JSON with the name, the permission count and <c>clonedFrom</c>).</summary>
    AccessProfileCreated,

    /// <summary>An access profile was updated (<c>Identifier</c> is the profile id; the detail is JSON with the name from and to, the added and removed permission ids and the version).</summary>
    AccessProfileUpdated,

    /// <summary>An access profile was deleted (<c>Identifier</c> is the profile id; the detail is JSON with the name and the permission count).</summary>
    AccessProfileDeleted,

    /// <summary>The access of a user changed: the active flag or the profiles they hold (<c>Identifier</c> is the user id; the detail is JSON with <c>isActive</c> from and to and the added and removed profile ids).</summary>
    UserAccessChanged,

    /// <summary>A grant was refused by the escalation rules (<c>Identifier</c> is the profile or user id; the detail is JSON with the permission or profile that was refused).</summary>
    AccessGrantRefused,

    /// <summary>An administrator viewed the memory graph of another user (<c>Identifier</c> is the target user id; the detail is JSON with the mode, the filters that were set, never the text, and the node count).</summary>
    MemoryGraphViewed,

    /// <summary>An administrator read the full content of another user's memory through the graph (<c>Identifier</c> is the memory id; the detail names the target user).</summary>
    MemoryGraphMemoryRead,

    /// <summary>An administrator retried failed or dead extraction jobs (<c>Identifier</c> is the target user id; the detail is JSON with the count).</summary>
    MemoryGraphJobsRetried,

    /// <summary>The memories of a user were exported together with their graph by someone other than the user (<c>Identifier</c> is the target user id; the detail is JSON with the counts).</summary>
    MemoryExported,

    /// <summary>An administrator changed the memory graph extraction settings of the tenant memory policy (<c>Identifier</c> is <c>memory-graph-extraction</c>; the detail is JSON with the previous and the new values, never a credential).</summary>
    MemoryGraphPolicyChanged,

    /// <summary>An administrator changed the memory embedding of the tenant memory policy (<c>Identifier</c> is <c>memory-embedding</c>; the detail is JSON with the previous and the new module, model and dimensions).</summary>
    MemoryEmbeddingPolicyChanged,

    /// <summary>An administrator started a re-embedding or a backfill of the memory vectors (<c>Identifier</c> is the run id; the detail is JSON with the mode and the target profile).</summary>
    MemoryEmbeddingReindexStarted,

    /// <summary>An administrator cancelled the re-embedding or the backfill of the memory vectors (<c>Identifier</c> is the run id).</summary>
    MemoryEmbeddingReindexCancelled,

    /// <summary>An administrator put failed or dead memory vector jobs back to pending (<c>Identifier</c> is <c>memory-vector-jobs</c>; the detail is JSON with the count).</summary>
    MemoryVectorJobsRequeued,

    /// <summary>Someone downloaded the original file of a knowledge base document (<c>Identifier</c> is the document id; the detail is JSON with the collection id, the file name and the size).</summary>
    KnowledgeSourceDownloaded,

    /// <summary>A user created a personal access token (<c>Identifier</c> is the token id; the detail is JSON with the name, the permissions and the expiry, never the value).</summary>
    PersonalTokenCreated,

    /// <summary>A personal access token was revoked by its owner or by an administrator (<c>Identifier</c> is the token id; the detail names who revoked it).</summary>
    PersonalTokenRevoked,

    /// <summary>An administrator created an outbound webhook (<c>Identifier</c> is the subscription id; the detail is JSON with the host of the address and the event types, never the secret or the path).</summary>
    WebhookCreated,

    /// <summary>An administrator changed an outbound webhook (<c>Identifier</c> is the subscription id; the detail lists the changed fields).</summary>
    WebhookChanged,

    /// <summary>An administrator replaced the signing secret of an outbound webhook (<c>Identifier</c> is the subscription id; the detail never carries a secret).</summary>
    WebhookSecretRotated,

    /// <summary>An administrator deleted an outbound webhook and its delivery log (<c>Identifier</c> is the subscription id).</summary>
    WebhookDeleted,

    /// <summary>An administrator sent a delivery again by hand (<c>Identifier</c> is the new delivery id; the detail names the delivery it repeats).</summary>
    WebhookResent,

    /// <summary>An operator started, or asked for a dry run of, the re-encryption of every stored secret with the current key (<c>Identifier</c> is the run id; the detail says whether it was a dry run, never a value).</summary>
    SecretRecryptionStarted,

    /// <summary>Someone listed the long-term memories of another user (<c>Identifier</c> is the target user id; the detail is JSON with the count, never the text).</summary>
    MemoriesListedByOther,

    /// <summary>Someone erased one or more memories of another user (<c>Identifier</c> is the target user id; the detail is JSON with the memory ids or the count, never the text).</summary>
    MemoriesErasedByOther,

    /// <summary>An administrator searched the live memories of the tenant (<c>Identifier</c> is the user id the search was narrowed to, or <c>*</c> for every user; the detail is JSON with the names of the filters used and the counts, never the searched text).</summary>
    MemoriesBrowsed,

    /// <summary>An administrator listed the media of another user (<c>Identifier</c> is the target user id; the detail is JSON with the count).</summary>
    MediaListedByAdmin,

    /// <summary>An administrator asked to delete one media item of another user (<c>Identifier</c> is the target user id; the detail is JSON with the media id), written before the deletion.</summary>
    MediaDeletedByAdmin,

    /// <summary>A password reset token was issued (<c>Identifier</c> is the user id; the actor is the user or the administrator; never the token).</summary>
    PasswordResetIssued,

    /// <summary>A password was set with a reset token and the sessions were revoked (<c>Identifier</c> is the user id; never a password).</summary>
    PasswordReset,

    /// <summary>A person discarded the end of one of their conversations (<c>Identifier</c> is the session id; the detail is JSON with the counts, never the text).</summary>
    ConversationHistoryDiscarded,

    /// <summary>An administrator deleted a deactivated user (<c>Identifier</c> is the user id; the detail is JSON with the profile ids held, never a name or an e-mail).</summary>
    UserDeleted,

    /// <summary>An administrator erased the data of a user being deleted (<c>Identifier</c> is the user id; the detail is JSON with the counts, never content).</summary>
    UserDataErased,

    /// <summary>The work plan limits or approval mode of the organization were saved (<c>Identifier</c> is <c>plan-settings</c>; the detail is JSON with the new values).</summary>
    PlanSettingsChanged,

    /// <summary>An administrator linked a channel sender to a user (<c>Identifier</c> is the link id; the detail names the channel, account and user).</summary>
    ChannelSenderLinked,

    /// <summary>An administrator revoked a channel sender link (<c>Identifier</c> is the link id).</summary>
    ChannelSenderRevoked,

    /// <summary>A yes or no received on a channel was not accepted (<c>Identifier</c> is the tool call id; the detail names the prompt, message and cause, never text).</summary>
    ChannelApprovalRefused,

    /// <summary>The WhatsApp configuration of the organization was saved (<c>Identifier</c> is <c>whatsapp-settings</c>; the detail names the mode, number id and which secret references changed, never a value).</summary>
    WhatsAppSettingsChanged,

    /// <summary>A person proved they hold a linked number (<c>Identifier</c> is the link id; the number is masked).</summary>
    ChannelSenderConfirmed,

    /// <summary>A confirmation code was refused (<c>Identifier</c> is the link id; the detail names the cause, never the code).</summary>
    ChannelSenderRefused,

    /// <summary>An administrator paused a channel sender link (<c>Identifier</c> is the link id).</summary>
    ChannelSenderPaused,

    /// <summary>An administrator resumed a paused channel sender link (<c>Identifier</c> is the link id).</summary>
    ChannelSenderResumed,

    /// <summary>The month's WhatsApp spend reached the warning share of the ceiling (<c>Identifier</c> is <c>whatsapp-spend</c>; the detail gives the amounts).</summary>
    WhatsAppSpendWarning,
    /// <summary>An administrator changed what a linked number may do or until when (<c>Identifier</c> is the link id).</summary>
    ChannelSenderPermissionsChanged,

    /// <summary>A user signed out: the session of the token used ended (<c>Identifier</c> is the user id; the detail never carries a token).</summary>
    SignedOut,

    /// <summary>A user ended every one of their sessions in the tenant, the current one included (<c>Identifier</c> is the user id).</summary>
    SignedOutEverywhere,

    /// <summary>A change of the second factor ended every other session of the user (<c>Identifier</c> is the user id).</summary>
    OtherSessionsRevoked,

    /// <summary>A user accepted the notice shown before the microphone is used (<c>Identifier</c> is <c>voice-consent</c>).</summary>
    VoiceConsentAccepted,

    /// <summary>Audio was turned into text (<c>Identifier</c> is the stored media id or empty; the detail names the engine and length, never the words).</summary>
    VoiceTranscribed,

    /// <summary>An administrator saved the voice limits or engines (<c>Identifier</c> is <c>voice-settings</c>).</summary>
    VoiceSettingsChanged,

    /// <summary>A reply was read aloud (<c>Identifier</c> is the chat session id, empty for none; the detail names the engine and the number of characters, never the text).</summary>
    VoiceSynthesized,

    /// <summary>An administrator saved or removed the home connection (<c>Identifier</c> is <c>home</c>; the detail never carries the token).</summary>
    HomeConnectionChanged,

    /// <summary>An administrator changed who may use which entities of the home (<c>Identifier</c> is the user id or the profile).</summary>
    HomeGrantsChanged,

    /// <summary>The account-linking client of the tenant changed (<c>Identifier</c> is the client id; the detail never carries the secret).</summary>
    OAuthClientChanged,

    /// <summary>A user approved linking their account after signing in with the second factor (<c>Identifier</c> is the client id).</summary>
    OAuthLinkAuthorized,

    /// <summary>An account-linking attempt was refused or cancelled (<c>Identifier</c> is the client id).</summary>
    OAuthLinkRefused,

    /// <summary>A linked device was unlinked (<c>Identifier</c> is the device id).</summary>
    OAuthLinkRevoked,

    /// <summary>An authorization code or a replaced refresh token was used again; the device was unlinked (<c>Identifier</c> is the device id).</summary>
    OAuthReplayDetected,

    /// <summary>A user linked their Alexa voice with a code (<c>Identifier</c> is the voice link id).</summary>
    AlexaVoiceLinked,

    /// <summary>A user unlinked an Alexa voice (<c>Identifier</c> is the voice link id).</summary>
    AlexaVoiceUnlinked,

    /// <summary>An administrator saved or removed the Telegram bot token (<c>Identifier</c> is <c>telegram:bot-token</c>; the entry never carries it).</summary>
    TelegramBotTokenChanged,

    /// <summary>An administrator created an agent (<c>Identifier</c> is the agent name).</summary>
    AgentCreated,

    /// <summary>An administrator changed an agent of the tenant (<c>Identifier</c> is the agent name; the detail lists the changed fields, never their values).</summary>
    AgentUpdated,

    /// <summary>An administrator deleted an agent (<c>Identifier</c> is the agent name).</summary>
    AgentDeleted,

    /// <summary>An administrator changed the run limits of the organization's agents (<c>Identifier</c> is <c>agent-run-limits</c>).</summary>
    AgentRunLimitsChanged
}

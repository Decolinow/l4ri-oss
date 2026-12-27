using Lari.AI.Core.Agents.Domain;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Host configuration (<c>Runtime:CliAgents</c>) for the Claude Code, Codex and OpenCode
/// execution backends. Disabled unless <see cref="Enabled"/> is set explicitly.
/// </summary>
public sealed class CliAgentOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Runtime:CliAgents";

    /// <summary>
    /// Whether the CLI backends are available. Default <c>false</c>; when <c>false</c>, <see cref="Validate"/> checks nothing.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Root for per-attempt private workspaces. Defaults to a folder under the system temp path.</summary>
    public string? WorkspaceRoot { get; set; }

    /// <summary>
    /// Root of the resumable session directories (and their sealed files). Absolute. Defaults to <c>WorkspaceRoot/sessions</c>, which is one
    /// process. Replicas that resume a session on any pod point it at the shared volume, while <see cref="WorkspaceRoot"/> stays per pod: an
    /// attempt runs on one pod and its child process works in a local directory.
    /// </summary>
    public string? SessionsRoot { get; set; }

    /// <summary>
    /// Longest time, in seconds, one attempt may run before it is stopped. Default 600; must be positive.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>
    /// Base64 256-bit key. When set, resumable session directories are kept encrypted at rest (AES-256-GCM) and exist in
    /// plaintext only while an attempt runs. Keep it in user secrets or a key vault, never in the repository.
    /// </summary>
    public string? SessionEncryptionKey { get; set; }

    /// <summary>
    /// Most characters of conversation history sent to the CLI; older turns beyond it are left out and the prompt says so. Default 400,000; must be positive.
    /// </summary>
    public int MaxContextCharacters { get; set; } = 400_000;

    /// <summary>
    /// Most CLI processes that may run at the same time on this host (each attempt starts one, and a delegated agent can start
    /// another). A further attempt waits up to <see cref="ProcessQueueSeconds"/> for a slot and is then refused as retryable.
    /// </summary>
    public int MaxConcurrentProcesses { get; set; } = 8;

    /// <summary>How long an attempt waits for a process slot before it is refused. 0 refuses at once.</summary>
    public int ProcessQueueSeconds { get; set; } = 30;

    /// <summary>
    /// How many times one run may pause for an approval before it fails with a provider error. Every operation that needs an
    /// approval ends the attempt and the run waits, then continues with a new attempt, so a CLI that keeps asking is bounded.
    /// </summary>
    public int MaxApprovalPausesPerRun { get; set; } = 5;

    /// <summary>
    /// <see cref="CliBudgetPolicy.Estimate"/> (default) admits against an estimate and settles afterwards, so a run can
    /// overshoot. <see cref="CliBudgetPolicy.RequireContainment"/> refuses a run before spawn when a limited budget
    /// applies and the selected profile is not attested as containing spend.
    /// </summary>
    public CliBudgetPolicy BudgetPolicy { get; set; } = CliBudgetPolicy.Estimate;

    /// <summary>Limits of the per-attempt metering gateway used by profiles with <see cref="CliBudgetContainment.Gateway"/>.</summary>
    public CliGatewayOptions Gateway { get; set; } = new();

    /// <summary>The execution profiles. Each needs an <c>Id</c> and a <c>TenantId</c>; empty by default.</summary>
    public List<CliProfileOptions> Profiles { get; set; } = [];

    /// <summary>
    /// Binds the <c>Runtime:CliAgents</c> section. A list of allowed extensions written in the configuration replaces the default list instead of adding to it.
    /// </summary>
    public static CliAgentOptions Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        var options = section.Get<CliAgentOptions>() ?? new CliAgentOptions();
        // The binder adds to a collection that already has items, so a configured extension list would only grow the defaults.
        // A list the operator wrote replaces them (the profiles line up by position).
        var configured = section.GetSection("Profiles").GetChildren().ToList();
        for (var index = 0; index < Math.Min(configured.Count, options.Profiles.Count); index++)
        {
            var extensions = configured[index].GetSection("Attachments:AllowedExtensions").GetChildren()
                .Select(child => child.Value).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToList();
            if (extensions.Count > 0) options.Profiles[index].Attachments.AllowedExtensions = new HashSet<string>(extensions);
            var artifactExtensions = configured[index].GetSection("Artifacts:AllowedExtensions").GetChildren()
                .Select(child => child.Value).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToList();
            if (artifactExtensions.Count > 0) options.Profiles[index].Artifacts.AllowedExtensions = new HashSet<string>(artifactExtensions);
        }
        return options;
    }

    /// <summary>Validates the configuration and throws with an actionable message when it is unsafe.</summary>
    public void Validate()
    {
        if (!Enabled) return;
        if (TimeoutSeconds <= 0) throw new InvalidOperationException($"{SectionName}:TimeoutSeconds must be positive.");
        if (MaxContextCharacters <= 0) throw new InvalidOperationException($"{SectionName}:MaxContextCharacters must be positive.");
        if (MaxConcurrentProcesses < 1) throw new InvalidOperationException($"{SectionName}:MaxConcurrentProcesses must be at least 1.");
        if (ProcessQueueSeconds < 0) throw new InvalidOperationException($"{SectionName}:ProcessQueueSeconds must not be negative.");
        if (MaxApprovalPausesPerRun < 1) throw new InvalidOperationException($"{SectionName}:MaxApprovalPausesPerRun must be at least 1.");
        if (Gateway.MaxRequestBytes < 1024) throw new InvalidOperationException($"{SectionName}:Gateway:MaxRequestBytes must be at least 1024.");
        if (Gateway.MaxConcurrentUpstream < 1) throw new InvalidOperationException($"{SectionName}:Gateway:MaxConcurrentUpstream must be at least 1.");
        if (!string.IsNullOrWhiteSpace(SessionEncryptionKey) && !CliSessionVault.IsValidKey(SessionEncryptionKey))
            throw new InvalidOperationException($"{SectionName}:SessionEncryptionKey must be a base64 encoded 256-bit key.");
        if (WorkspaceRoot is not null && !Path.IsPathFullyQualified(WorkspaceRoot))
            throw new InvalidOperationException($"{SectionName}:WorkspaceRoot must be an absolute path.");
        if (SessionsRoot is not null && !Path.IsPathFullyQualified(SessionsRoot))
            throw new InvalidOperationException($"{SectionName}:SessionsRoot must be an absolute path.");
        foreach (var profile in Profiles)
        {
            var label = $"{SectionName}:Profiles:{profile.Id}";
            if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.TenantId))
                throw new InvalidOperationException($"{SectionName}: every profile needs Id and TenantId.");
            if (profile.ExecutionKind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex or AgentExecutionKinds.OpenCode))
                throw new InvalidOperationException($"{label}: ExecutionKind must be claude-code, codex or opencode.");
            if (!string.IsNullOrWhiteSpace(profile.MinimumVersion) && !Version.TryParse(profile.MinimumVersion, out _))
                throw new InvalidOperationException($"{label}: MinimumVersion must be a version such as 2.1.259.");
            if (profile.MaxBudgetUsd < 0 || (profile.MaxBudgetUsd > 0 && profile.ExecutionKind != AgentExecutionKinds.ClaudeCode))
                throw new InvalidOperationException($"{label}: MaxBudgetUsd must not be negative and applies to claude-code only.");
            if (!string.IsNullOrWhiteSpace(profile.OutputSchema))
            {
                if (profile.ExecutionKind == AgentExecutionKinds.OpenCode)
                    throw new InvalidOperationException($"{label}: OutputSchema is not supported by opencode.");
                try { JsonSchemaSubset.ParseSchema(profile.OutputSchema); }
                catch (InvalidOperationException ex) { throw new InvalidOperationException($"{label}: {ex.Message}"); }
            }
            if (profile.Resume.Enabled && (profile.ExecutionKind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex) || profile.Resume.TtlMinutes <= 0))
                throw new InvalidOperationException($"{label}: Resume applies to claude-code and codex only and needs a positive TtlMinutes.");
            if (profile.Delegation.Enabled && (profile.ExecutionKind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex) || profile.Delegation.MaxDelegations <= 0))
                throw new InvalidOperationException($"{label}: Delegation applies to claude-code and codex only and needs a positive MaxDelegations.");
            if (profile.Attachments.Enabled)
            {
                var attachments = profile.Attachments;
                if (!profile.Workspace.Enabled)
                    throw new InvalidOperationException($"{label}: Attachments need Workspace.Enabled, because the CLI reads them through the workspace tools.");
                if (attachments.MaxFiles <= 0 || attachments.MaxFileBytes <= 0 || attachments.MaxTotalBytes < attachments.MaxFileBytes
                    || attachments.AllowedExtensions.Count == 0 || attachments.AllowedExtensions.Any(e => !e.StartsWith('.') || e.Length < 2))
                    throw new InvalidOperationException($"{label}: Attachments limits must be positive and extensions must start with a dot.");
            }
            if (profile.Artifacts.Enabled)
            {
                var artifacts = profile.Artifacts;
                if (!profile.Workspace.Enabled)
                    throw new InvalidOperationException($"{label}: Artifacts need Workspace.Enabled, because the CLI writes them through the workspace tools.");
                if (artifacts.MaxFiles <= 0 || artifacts.MaxFileBytes <= 0 || artifacts.MaxTotalBytes < artifacts.MaxFileBytes
                    || artifacts.AllowedExtensions.Count == 0 || artifacts.AllowedExtensions.Any(e => !e.StartsWith('.') || e.Length < 2))
                    throw new InvalidOperationException($"{label}: Artifacts limits must be positive and extensions must start with a dot.");
            }
            if (profile.Workspace.Enabled)
            {
                var workspace = profile.Workspace;
                if (workspace.MaxFileBytes <= 0 || workspace.MaxWrittenBytes <= 0 || workspace.MaxListEntries <= 0
                    || workspace.CommandTimeoutSeconds <= 0 || workspace.MaxCommandOutputBytes <= 0 || workspace.ApprovalMinutes <= 0)
                    throw new InvalidOperationException($"{label}: Workspace limits must be positive.");
                if (workspace.ApprovalRequired.Any(op => Array.IndexOf(CliWorkspaceToolGateway.Operations, op) < 0))
                    throw new InvalidOperationException($"{label}: Workspace.ApprovalRequired names an unknown operation.");
                foreach (var command in workspace.Commands)
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(command.Name ?? string.Empty, "^[a-zA-Z0-9_-]{1,32}$")
                        || !Path.IsPathFullyQualified(command.Executable ?? string.Empty))
                        throw new InvalidOperationException($"{label}: every workspace command needs a simple Name and an absolute Executable.");
                    if (!string.IsNullOrEmpty(command.ArgumentPattern))
                    {
                        try { _ = new System.Text.RegularExpressions.Regex(command.ArgumentPattern); }
                        catch (ArgumentException) { throw new InvalidOperationException($"{label}: command '{command.Name}' has an invalid ArgumentPattern."); }
                    }
                }
                if (workspace.Commands.GroupBy(c => c.Name).Any(g => g.Count() > 1))
                    throw new InvalidOperationException($"{label}: workspace command names must be unique.");
            }
            if (!profile.Enabled) continue;
            if (!Path.IsPathFullyQualified(profile.Executable ?? string.Empty))
                throw new InvalidOperationException($"{label}: Executable must be an absolute path.");
            // A batch shim goes through cmd.exe, which does not take the arguments the adapters build (quotes in JSON are lost).
            var shimExtension = Path.GetExtension(profile.Executable!);
            if (shimExtension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || shimExtension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{label}: Executable must be a native executable, not a .cmd or .bat shim.");
            foreach (var connection in profile.Connections.Where(c => c.Enabled))
            {
                var supported = CliProviderSupport.IsSupported(profile.ExecutionKind, connection.Provider);
                if (!supported)
                    throw new InvalidOperationException(
                        $"{label}: provider '{connection.Provider}' is not qualified for {profile.ExecutionKind}.");
                if (string.IsNullOrWhiteSpace(connection.Id) || connection.Models.Count == 0)
                    throw new InvalidOperationException($"{label}: connections need an Id and at least one model.");
                if (!string.IsNullOrWhiteSpace(connection.BaseUrl)
                    && !(Uri.TryCreate(connection.BaseUrl, UriKind.Absolute, out var baseUrl) && baseUrl.Scheme is "http" or "https"))
                    throw new InvalidOperationException($"{label}: connection '{connection.Id}' BaseUrl must be an absolute http or https URL.");
                if (connection.Provider is "azure-openai" or "openai-compatible" && string.IsNullOrWhiteSpace(connection.BaseUrl))
                    throw new InvalidOperationException($"{label}: connection '{connection.Id}' ({connection.Provider}) needs a BaseUrl.");
                // A Bedrock or Vertex connection authenticates with its cloud identity; its settings are validated below.
                var cloudIdentity = profile.ExecutionKind == AgentExecutionKinds.ClaudeCode
                    && connection.Provider is ClaudeCodeEnvironment.Bedrock or ClaudeCodeEnvironment.Vertex;
                if (!cloudIdentity && string.IsNullOrWhiteSpace(connection.ApiKey))
                    throw new InvalidOperationException($"{label}: connection '{connection.Id}' has no ApiKey configured.");
                if (ClaudeCodeEnvironment.ProviderReferenceProblem(connection.ApiKey, connection.Provider) is { } providerProblem)
                    throw new InvalidOperationException($"{label}: connection '{connection.Id}' {providerProblem}");
                if (ClaudeCodeEnvironment.IsSecretReference(connection.ApiKey)
                    && !ClaudeCodeEnvironment.IsValidSecretKey(ClaudeCodeEnvironment.SecretReferenceKey(connection.ApiKey)))
                    throw new InvalidOperationException($"{label}: connection '{connection.Id}' ApiKey is a secret reference with an invalid key; use secret:<key> (letters, digits, '.', '_' or '-').");
                if (profile.ExecutionKind == AgentExecutionKinds.ClaudeCode)
                {
                    var report = ClaudeCodeEnvironment.Validate(connection.Provider, connection, profile.BudgetContainment);
                    if (report.Errors.Count > 0)
                        throw new InvalidOperationException($"{label}: {string.Join(" ", report.Errors)}");
                }
                if (profile.BudgetContainment == CliBudgetContainment.Gateway
                    && (!CliGatewayRouting.IsSupported(connection.Provider)
                        || (string.IsNullOrWhiteSpace(connection.BaseUrl) && CliGatewayRouting.DefaultBaseUrl(profile.ExecutionKind, connection.Provider) is null)))
                    throw new InvalidOperationException(
                        $"{label}: BudgetContainment Gateway does not support provider '{connection.Provider}' (supported: anthropic, openai, azure-openai, openai-compatible, openrouter, opencode).");
            }
        }
    }

    /// <summary>Non-fatal findings of the Claude Code settings (a model id that does not look like the provider's format, a missing credential source), for the start-up log.</summary>
    public IReadOnlyList<string> Warnings() => Profiles
        .Where(profile => profile.Enabled && profile.ExecutionKind == AgentExecutionKinds.ClaudeCode)
        .SelectMany(profile => profile.Connections.Where(connection => connection.Enabled
                && ClaudeCodeEnvironment.Providers.Contains(connection.Provider))
            .SelectMany(connection => ClaudeCodeEnvironment.Validate(connection.Provider, connection, profile.BudgetContainment).Warnings
                .Select(warning => $"{SectionName}:Profiles:{profile.Id}: {warning}")))
        .ToArray();

    /// <summary>
    /// Fails when an enabled profile (or one of its workspace commands) names a file that does not exist. Kept apart from
    /// <see cref="Validate"/> because it looks at the file system; the host runs it once at registration.
    /// </summary>
    public void ValidateExecutables()
    {
        foreach (var profile in Profiles.Where(profile => profile.Enabled))
        {
            var label = $"{SectionName}:Profiles:{profile.Id}";
            if (!File.Exists(profile.Executable))
                throw new InvalidOperationException($"{label}: Executable '{profile.Executable}' was not found.");
            if (!profile.Workspace.Enabled) continue;
            foreach (var command in profile.Workspace.Commands.Where(command => !File.Exists(command.Executable)))
                throw new InvalidOperationException($"{label}: workspace command '{command.Name}' Executable '{command.Executable}' was not found.");
        }
    }

    /// <summary>
    /// Builds the catalog of profiles and connections the resolver selects from. A negative <c>MaxTokensPerAttempt</c> counts as 0; a gateway profile always derives its allowance from the budget.
    /// </summary>
    public CliExecutionCatalog BuildCatalog() => new(Profiles.Select(profile => new CliExecutionProfile(
        profile.Id, profile.TenantId, profile.ExecutionKind, profile.Revision, profile.Enabled,
        profile.Connections.Select(connection => new CliProviderConnection(
            connection.Id, connection.Provider, connection.Revision, connection.Enabled,
            connection.Models.ToArray())).ToArray())
    {
        BudgetContained = profile.BudgetContainment is CliBudgetContainment.Enforced or CliBudgetContainment.Gateway,
        GatewayMetered = profile.BudgetContainment == CliBudgetContainment.Gateway,
        MaxTokensPerAttempt = Math.Max(0, profile.MaxTokensPerAttempt),
        // The gateway enforces the remaining budget, so a gateway profile always derives its allowance from it.
        CapFromBudget = profile.CapFromBudget || profile.BudgetContainment == CliBudgetContainment.Gateway,
        MaxDelegationsPerAttempt = profile.Delegation.Enabled ? Math.Max(0, profile.Delegation.MaxDelegations) : 0
    }));
}

/// <summary>
/// One execution profile: a CLI (Claude Code, Codex or OpenCode) for one tenant with its limits and provider connections.
/// </summary>
public sealed class CliProfileOptions
{
    /// <summary>Identifier of the profile. Required.</summary>
    public string Id { get; set; } = string.Empty;
    /// <summary>Tenant that may use the profile. Required.</summary>
    public string TenantId { get; set; } = string.Empty;
    /// <summary>The CLI: <c>claude-code</c>, <c>codex</c> or <c>opencode</c>.</summary>
    public string ExecutionKind { get; set; } = string.Empty;
    /// <summary>
    /// Revision label. A session is resumed only when its profile revision is unchanged. Default <c>1</c>.
    /// </summary>
    public string Revision { get; set; } = "1";
    /// <summary>
    /// Whether the profile is used. Default <c>true</c>; a disabled profile is not checked for its executable or connections.
    /// </summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Absolute path to the pinned CLI executable.</summary>
    public string? Executable { get; set; }

    /// <summary>
    /// The lowest CLI version (for example <c>2.1.259</c>) this profile accepts. At host start the CLI is asked for its version
    /// and the host refuses to start when it is lower, or when it cannot be read. Empty means no requirement.
    /// </summary>
    public string? MinimumVersion { get; set; }

    /// <summary>
    /// An operator attestation, which Lari cannot verify: set <see cref="CliBudgetContainment.Enforced"/> only when the
    /// provider key carries its own spend limit or the route goes through a gateway that blocks at the cap.
    /// <see cref="CliBudgetContainment.Gateway"/> instead routes the attempt through Lari's own metering gateway, which Lari can verify:
    /// it refuses a model call that does not fit in the remaining allowance, so spend overshoots by at most the calls in flight.
    /// </summary>
    public CliBudgetContainment BudgetContainment { get; set; } = CliBudgetContainment.None;

    /// <summary>
    /// Ends an attempt (and reports a budget breach) once the usage its CLI has reported passes this many tokens. Only as
    /// fine as the CLI's own reporting: OpenCode reports per step, while Claude Code and Codex report at the end of the turn.
    /// </summary>
    public int MaxTokensPerAttempt { get; set; }

    /// <summary>
    /// Lowers the attempt's cap to the lowest remaining token budget that applies to the caller (less tokens already held by
    /// running attempts), so a tenant with 10,000 tokens left cannot start an attempt that is only stopped at a larger static
    /// cap. For Claude Code under a USD budget, <c>--max-budget-usd</c> becomes the lower of <see cref="MaxBudgetUsd"/> and the
    /// remaining USD budget. Not a containment: CLIs that report usage only at the end of a turn can still overshoot by one
    /// turn. Off by default.
    /// </summary>
    public bool CapFromBudget { get; set; }

    /// <summary>
    /// Claude Code only: passed as <c>--max-budget-usd</c>, so the CLI itself stops once its estimated spend passes this
    /// amount (0 = no limit). It is the CLI's own estimate, not a provider-enforced cap.
    /// </summary>
    public decimal MaxBudgetUsd { get; set; }

    /// <summary>
    /// A JSON Schema the final answer must satisfy (Claude Code <c>--json-schema</c>, Codex <c>--output-schema</c>; OpenCode
    /// cannot enforce one and is refused). Lari also validates the final text itself and fails the run on a violation. Only the
    /// keywords <see cref="JsonSchemaSubset"/> can enforce are accepted.
    /// </summary>
    public string? OutputSchema { get; set; }

    /// <summary>Typed workspace operations for this profile. Disabled unless <c>Enabled</c> is set.</summary>
    public CliWorkspaceOptions Workspace { get; set; } = new();

    /// <summary>External session persistence and resume for this profile. Claude Code and Codex only; off by default.</summary>
    public CliResumeOptions Resume { get; set; } = new();

    /// <summary>Delegation: lets the attempt call other Lari agents through the bridge. Off by default.</summary>
    public CliDelegationOptions Delegation { get; set; } = new();

    /// <summary>Attachments: copies the caller's attached files into the attempt's workspace. Off by default.</summary>
    public CliAttachmentOptions Attachments { get; set; } = new();

    /// <summary>Artifacts: keeps the text files the attempt wrote under <c>artifacts/</c> and makes them downloadable from the run. Off by default.</summary>
    public CliArtifactOptions Artifacts { get; set; } = new();
    /// <summary>The provider connections (credentials and models) the profile may use.</summary>
    public List<CliConnectionOptions> Connections { get; set; } = [];
}

/// <summary>
/// Typed, validated file and command operations offered through the tool bridge (see <see cref="CliWorkspaceToolGateway"/>).
/// Off by default; the CLI's own shell, editors and web tools stay denied either way.
/// </summary>
public sealed class CliWorkspaceOptions
{
    /// <summary>
    /// Whether the workspace operations are offered. Default <c>false</c>. Attachments and artifacts need it.
    /// </summary>
    public bool Enabled { get; set; }
    /// <summary>
    /// Largest file, in bytes, <c>read_file</c> returns. Default 262,144 (256 KiB); must be positive.
    /// </summary>
    public int MaxFileBytes { get; set; } = 256 * 1024;
    /// <summary>
    /// Limit, in bytes, on what <c>write_file</c> writes. Default 1 MiB; must be positive.
    /// </summary>
    public long MaxWrittenBytes { get; set; } = 1024 * 1024;
    /// <summary>Most entries <c>list_dir</c> returns; the result says how many more there are. Default 1,000; must be positive.</summary>
    public int MaxListEntries { get; set; } = 1_000;
    /// <summary>Seconds a <c>run_command</c> may run. Default 30; must be positive.</summary>
    public int CommandTimeoutSeconds { get; set; } = 30;
    /// <summary>Most characters of command output returned: the beginning and the end are kept with a marker for what lies between. Default 262,144 (256 KiB); must be positive.</summary>
    public int MaxCommandOutputBytes { get; set; } = 256 * 1024;
    /// <summary>Minutes an approval requested by an operation stays valid. Default 60; must be positive.</summary>
    public int ApprovalMinutes { get; set; } = 60;

    /// <summary>Operations (<c>read_file</c>, <c>list_dir</c>, <c>write_file</c>, <c>run_command</c>) that need a durable approval first.</summary>
    public HashSet<string> ApprovalRequired { get; set; } = ["write_file", "run_command"];

    /// <summary>The only commands <c>run_command</c> may start.</summary>
    public List<CliAllowedCommand> Commands { get; set; } = [];
}

/// <summary>
/// Explicit opt-in to keep one external CLI session per Lari session (Claude Code only). A resumed attempt sends only the
/// new turn; the session lives in a private directory under <c>SessionsRoot</c> (default <c>WorkspaceRoot/sessions</c>) that must sit on protected
/// storage, because it holds the CLI's transcript.
/// </summary>
public sealed class CliResumeOptions
{
    /// <summary>
    /// Whether sessions are kept and resumed. Default <c>false</c>; needs a positive <see cref="TtlMinutes"/> and a Claude Code or Codex profile.
    /// </summary>
    public bool Enabled { get; set; }
    /// <summary>How long an idle session is kept before it is removed.</summary>
    public int TtlMinutes { get; set; } = 60;
}

/// <summary>Lets a CLI attempt delegate work to other Lari agents. Claude Code and Codex only.</summary>
public sealed class CliDelegationOptions
{
    /// <summary>Whether delegation is offered. Default <c>false</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>Most delegations one attempt may start. Depth and cycles are limited by the runtime's own delegation limits.</summary>
    public int MaxDelegations { get; set; } = 3;
}

/// <summary>
/// Limits of the files a caller attaches for the CLI to read. Needs the workspace operations.
/// </summary>
public sealed class CliAttachmentOptions
{
    /// <summary>Whether attachments are copied into the workspace. Default <c>false</c>.</summary>
    public bool Enabled { get; set; }
    /// <summary>Most files per attempt. Default 5; must be positive.</summary>
    public int MaxFiles { get; set; } = 5;
    /// <summary>Largest file, in bytes. Default 1 MiB.</summary>
    public long MaxFileBytes { get; set; } = 1024 * 1024;
    /// <summary>Most bytes in total. Default 5 MiB; at least <see cref="MaxFileBytes"/>.</summary>
    public long MaxTotalBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Extensions (with the dot) an attachment may have; the CLI reads them as text through the workspace tools.</summary>
    public HashSet<string> AllowedExtensions { get; set; } = [".txt", ".md", ".json", ".csv", ".xml", ".yaml", ".yml", ".log"];
}

/// <summary>
/// Files the CLI writes under the reserved <c>artifacts/</c> directory of its workspace are collected when the attempt completes,
/// stored in the host's file store and listed on the run. Short-lived by default: they follow the file store's retention
/// (<c>Runtime:Tools:UploadRetentionHours</c>).
/// </summary>
public sealed class CliArtifactOptions
{
    /// <summary>Whether files written under <c>artifacts/</c> are collected. Default <c>false</c>.</summary>
    public bool Enabled { get; set; }
    /// <summary>Most files collected per attempt. Default 10; must be positive.</summary>
    public int MaxFiles { get; set; } = 10;
    /// <summary>Largest collected file, in bytes. Default 1 MiB.</summary>
    public long MaxFileBytes { get; set; } = 1024 * 1024;
    /// <summary>Most bytes collected in total. Default 5 MiB; at least <see cref="MaxFileBytes"/>.</summary>
    public long MaxTotalBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Extensions (with the dot) a collected file may have; binary content is never collected. A configured list replaces the default.</summary>
    public HashSet<string> AllowedExtensions { get; set; } = [".txt", ".md", ".json", ".csv", ".xml", ".yaml", ".yml", ".log"];
}

/// <summary>
/// A command the model may start through <c>run_command</c>. Only the commands listed in the profile can run.
/// </summary>
public sealed class CliAllowedCommand
{
    /// <summary>The name the model uses (letters, digits, <c>-</c>, <c>_</c>).</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Absolute path to the executable.</summary>
    public string Executable { get; set; } = string.Empty;
    /// <summary>Fixed arguments always passed first.</summary>
    public List<string> Arguments { get; set; } = [];
    /// <summary>Each extra argument the model supplies must match this whole-string pattern; empty means none are accepted.</summary>
    public string? ArgumentPattern { get; set; }
    /// <summary>Most extra arguments the model may add. Default 4.</summary>
    public int MaxExtraArguments { get; set; } = 4;
    /// <summary>Whether an extra argument may start with <c>-</c>.</summary>
    public bool AllowOptions { get; set; }
}

/// <summary>A provider connection of a profile: the credential, endpoint and models the CLI uses.</summary>
public sealed class CliConnectionOptions
{
    /// <summary>Identifier of the connection. Required for an enabled connection.</summary>
    public string Id { get; set; } = string.Empty;
    /// <summary><c>anthropic</c> or <c>openai</c> (OpenCode additionally accepts <c>openrouter</c> and <c>opencode</c>, the OpenCode Zen gateway with its free models).</summary>
    public string Provider { get; set; } = string.Empty;
    /// <summary>Revision label of the connection. Default <c>1</c>.</summary>
    public string Revision { get; set; } = "1";
    /// <summary>Whether the connection is used. Default <c>true</c>.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Credential injected only into the selected invocation. Keep it in user secrets or environment configuration.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Optional gateway or proxy endpoint for this connection (absolute http or https URL). Also how a spend-capping gateway is put in front of a CLI.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Azure OpenAI only (provider <c>azure-openai</c>, Codex): the <c>api-version</c> query parameter. BaseUrl is then required and
    /// points at the resource's <c>/openai</c> endpoint; the models are deployment names.
    /// </summary>
    public string? ApiVersion { get; set; }
    /// <summary>The model ids the connection may be used with. An enabled connection needs at least one.</summary>
    public List<string> Models { get; set; } = [];

    /// <summary>
    /// Claude Code only: the provider-specific environment of the CLI (Bedrock Region and credentials, Vertex project, model pins,
    /// prompt caching, thinking and output limits) and which of it a tenant may change. See <see cref="CliClaudeCodeSettings"/>.
    /// </summary>
    public CliClaudeCodeSettings ClaudeCode { get; set; } = new();
}

/// <summary>The provider/CLI combinations the open distribution has an adapter for.</summary>
public static class CliProviderSupport
{
    /// <summary>Whether the CLI kind has an adapter for the provider.</summary>
    public static bool IsSupported(string executionKind, string provider) => executionKind switch
    {
        AgentExecutionKinds.ClaudeCode => ClaudeCodeEnvironment.Providers.Contains(provider),
        AgentExecutionKinds.Codex => provider is "openai" or "azure-openai",
        AgentExecutionKinds.OpenCode => provider is "anthropic" or "openai" or "openrouter" or "opencode" or "openai-compatible",
        _ => false
    };
}

/// <summary>How a run is admitted against a spend budget.</summary>
public enum CliBudgetPolicy
{
    /// <summary>Admit against an estimate and settle afterwards; a run can overshoot the budget.</summary>
    Estimate = 0,
    /// <summary>
    /// Refuse a run before it starts when a limited budget applies and the profile does not contain spend.
    /// </summary>
    RequireContainment = 1
}

/// <summary>How a profile contains spend.</summary>
public enum CliBudgetContainment
{
    /// <summary>Nothing contains spend; the profile is admitted against an estimate.</summary>
    None = 0,

    /// <summary>Operator attestation that spend is capped outside Lari (a provider key with a limit, or the operator's own gateway).</summary>
    Enforced = 1,

    /// <summary>The attempt's model traffic goes through the in-host metering gateway, which meters each call and refuses calls past the allowance.</summary>
    Gateway = 2
}

/// <summary>Limits of the metering gateway (<c>Runtime:CliAgents:Gateway</c>).</summary>
public sealed class CliGatewayOptions
{
    /// <summary>Largest request body the gateway reads; a larger one is answered with 413.</summary>
    public int MaxRequestBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Most upstream requests one attempt's gateway runs at the same time; the others wait for a slot.</summary>
    public int MaxConcurrentUpstream { get; set; } = 4;
}

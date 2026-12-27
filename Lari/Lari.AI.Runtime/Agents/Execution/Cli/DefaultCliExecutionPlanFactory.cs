using Lari.AI.Core.Agents.Ports;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Builds a private, per-attempt process plan for Claude Code, Codex and OpenCode:
/// a fresh workspace and home directory, a minimal environment with only the selected
/// connection's credential, generated configuration, and the fixed non-interactive arguments. A profile with
/// <c>BudgetContainment: Gateway</c> gets the address and a per-attempt token of the metering gateway instead of the connection's
/// <c>BaseUrl</c> and key, which then never leave the host process.
/// </summary>
public sealed class DefaultCliExecutionPlanFactory(CliAgentOptions options, ICliApprovalStore? approvals = null, ICliSessionStore? sessions = null, Lari.AI.Runtime.Agents.Files.IAgentFileStore? files = null,
    Microsoft.Extensions.Logging.ILogger<DefaultCliExecutionPlanFactory>? logger = null,
    Lari.AI.Core.Modules.Ports.IModuleConfigStore? tenantSettings = null,
    Lari.AI.Runtime.Integrations.IntegrationSecrets? secrets = null,
    Lari.AI.Core.Billing.Ports.IPricingService? pricing = null,
    Lari.AI.Runtime.Billing.Application.BillingOptions? billing = null,
    Lari.AI.Core.Modules.Ports.IModuleRegistry? moduleRegistry = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
    Lari.AI.Core.Secrets.Ports.ISecretEncryptionService? encryption = null) : ICliExecutionPlanFactory
{
    private const string BridgeTokenVariable = "LARI_BRIDGE_TOKEN";

    // Feature names from `codex features list` (0.169); unknown names are ignored by Codex.
    private static readonly string[] CodexDisabledFeatures =
    [
        "shell_tool", "unified_exec", "apps", "plugins", "browser_use", "computer_use", "image_generation",
        "goals", "hooks", "multi_agent", "view_image", "skill_search", "tool_suggest", "memories"
    ];
    private static readonly string[] InheritedEnvironment = ["PATH", "SystemRoot", "windir", "ComSpec", "PATHEXT"];

    /// <summary>
    /// Builds the plan of an attempt: the private workspace, the environment with the credential, the arguments, the conversation context and the budget controls.
    /// </summary>
    public async ValueTask<CliExecutionPlan> CreateAsync(
        AgentExecutionContext context,
        CliExecutionSelection selection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(selection);
        cancellationToken.ThrowIfCancellationRequested();

        var profile = options.Profiles.SingleOrDefault(item =>
            item.Id == selection.Profile.Id && item.TenantId == selection.Profile.TenantId)
            ?? throw new LariException(LariErrorCategory.InvalidRequest, "The execution profile is unavailable.");
        var connection = profile.Connections.SingleOrDefault(item => item.Id == selection.Connection.Id)
            ?? throw new LariException(LariErrorCategory.InvalidRequest, "The provider connection is unavailable.");
        var kind = selection.Profile.ExecutionKind;
        if (!CliProviderSupport.IsSupported(kind, connection.Provider))
            throw new LariException(LariErrorCategory.InvalidRequest, "The provider is not supported by this execution type.");
        // A Bedrock or Vertex connection authenticates with its cloud identity, not with a key of its own.
        var cloudIdentity = kind == AgentExecutionKinds.ClaudeCode
            && connection.Provider is ClaudeCodeEnvironment.Bedrock or ClaudeCodeEnvironment.Vertex;
        if ((!cloudIdentity && string.IsNullOrWhiteSpace(connection.ApiKey)) || string.IsNullOrWhiteSpace(profile.Executable))
            throw new LariException(LariErrorCategory.Unauthorized, "The provider credential is unavailable.");

        var root = options.WorkspaceRoot ?? Path.Combine(Path.GetTempPath(), "lari-cli-agents");

        // External session resume: a Claude Code profile that opts in keeps one external session per Lari session. It is resumed only when the
        // store proves it is the same route and the same transcript; otherwise this is a normal, private attempt.
        CliSessionLease? lease = null;
        if (profile.Resume.Enabled && kind is AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex && sessions is not null
            && !string.IsNullOrEmpty(context.Request.SessionId))
        {
            lease = await sessions.AcquireAsync(
                context.Request.TenantId, CliSessionCleanup.Key(context.Request.SessionId), profile.Id, selection.Profile.Revision, connection.Id,
                selection.Connection.Revision, selection.Model, CliHistoryCursor.Expected(context.History),
                TimeSpan.FromMinutes(profile.Resume.TtlMinutes), TimeSpan.FromSeconds(options.TimeoutSeconds) + TimeSpan.FromMinutes(1),
                cancellationToken);
            foreach (var superseded in lease.Superseded) CliSessionVault.Delete(CliSessionVault.SessionDirectory(options, superseded));
        }
        var persistent = lease is { Persistent: true };
        var attempt = persistent ? CliSessionVault.SessionDirectory(options, lease!.Record.Id) : Path.Combine(root, Guid.NewGuid().ToString("N"));
        var vault = CliSessionVault.FromConfiguration(options.SessionEncryptionKey);
        // A session kept encrypted at rest is unpacked only for the attempt that resumes it.
        if (persistent && lease!.Resuming && vault is not null && !Directory.Exists(attempt)) vault.TryUnseal(attempt, lease.Record.Id);
        var resuming = lease is { Resuming: true } && Directory.Exists(attempt);
        if (lease is not null)
            LariDiagnostics.RecordCliResume(kind, !lease.Persistent ? "busy" : resuming ? "resumed"
                : lease.Superseded.Count > 0 || lease.Resuming ? "refused" : "started");
        var workspace = Path.Combine(attempt, "workspace");
        var home = Path.Combine(attempt, "home");
        var temp = Path.Combine(attempt, "tmp");
        foreach (var directory in new[] { workspace, home, temp }) Directory.CreateDirectory(directory);
        // An active plaintext session must never look idle to the janitor; a sealed file is rewritten by every attempt.
        if (persistent) Directory.SetLastWriteTimeUtc(attempt, DateTime.UtcNow);

        CliToolBridge? bridge = null;
        CliMeteringGateway? gateway = null;
        try
        {
            var environment = BaseEnvironment(home, temp);
            var systemPrompt = context.Agent.SystemPrompt ?? string.Empty;
            // The workspace operations need the user's tool permission; without them attached files could not be read.
            var workspaceAllowed = profile.Workspace.Enabled
                && await CliWorkspaceToolGateway.IsAllowedAsync(context.ToolGateway, cancellationToken);
            if (profile.Workspace.Enabled && !workspaceAllowed && profile.Attachments.Enabled && context.Request.AttachmentFileIds.Count > 0)
                throw new LariException(LariErrorCategory.PolicyDenied,
                    $"Attached files on this agent are read with the workspace tools, which need the {LariPermissions.ToolsExecute} permission.");
            // Attachments are validated and copied before anything starts, so a refused file fails the attempt cleanly.
            var staged = await CliAttachmentStager.StageAsync(
                files, profile.Attachments, workspace, context.Request.AttachmentFileIds,
                context.Request.TenantId, context.Request.UserId, context.Request.SessionId, cancellationToken);
            systemPrompt += CliAttachmentStager.Describe(staged);
            if (profile.Artifacts.Enabled && workspaceAllowed
                && await CliWorkspaceToolGateway.CanWriteAsync(context.ToolGateway, cancellationToken))
                systemPrompt += "\n\n## Files to hand back\nWrite any file the user should receive (text only) under artifacts/ with workspace_write_file. "
                    + "Only the files written there when you finish are kept; use plain file names.\n";
            context.Usage?.SetStagedAttachments(staged.Select(file =>
                new AttemptFile(file.FileId, file.OriginalName, file.WorkspacePath, file.Bytes, file.Sha256)).ToArray());
            // Model traffic of a gateway profile goes through the host: the CLI gets the gateway's address and a per-attempt token
            // wherever it would get the connection's BaseUrl and key.
            // A "secret:<key>" reference is read now, for the profile's tenant; the value lives only in this attempt's environment.
            var apiKey = await ResolveApiKeyAsync(context.Request.TenantId, connection.ApiKey, cancellationToken);
            var credential = apiKey;
            var baseUrl = connection.BaseUrl;
            if (profile.BudgetContainment == CliBudgetContainment.Gateway)
            {
                var upstreamUrl = string.IsNullOrWhiteSpace(connection.BaseUrl)
                    ? CliGatewayRouting.DefaultBaseUrl(kind, connection.Provider) : connection.BaseUrl;
                if (!CliGatewayRouting.IsSupported(connection.Provider) || !Uri.TryCreate(upstreamUrl, UriKind.Absolute, out var upstream))
                    throw new LariException(LariErrorCategory.InvalidRequest, "The provider is not supported by the metering gateway.");
                try
                {
                    gateway = CliMeteringGateway.Start(kind, new CliGatewayUpstream(connection.Provider, upstream, apiKey!),
                        context.Usage ?? new AgentExecutionUsage(), options.Gateway, TimeSpan.FromSeconds(options.TimeoutSeconds), logger,
                        price: pricing is null ? null : async (model, token) => await pricing.GetPricingAsync(connection.Provider, model, token),
                        unpricedPolicy: billing?.UnpricedModelPolicy ?? Lari.AI.Runtime.Billing.Application.UnpricedModelPolicy.Warn);
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
                {
                    throw new LariException(LariErrorCategory.ProviderError, "The metering gateway could not be started.");
                }
                credential = gateway.Token;
                baseUrl = gateway.BaseUrl;
            }
            IReadOnlyList<string> arguments;
            var outputSchema = string.IsNullOrWhiteSpace(profile.OutputSchema) ? null : JsonSchemaSubset.ParseSchema(profile.OutputSchema);

            // The bridge lives exactly as long as this attempt; the token reaches the CLI only through its
            // environment, never through a file or the arguments.
            bridge = await CliToolBridge.TryStartAsync(
                profile.Workspace.Enabled
                    ? new CliWorkspaceToolGateway(context.ToolGateway, workspace, profile.Workspace, approvals,
                        context.Request.TenantId, context.Request.UserId, context.Request.SessionId ?? string.Empty,
                        profile.Id + "\n" + selection.Profile.Revision, context.Usage, context.RunId.Value, profile.Artifacts.Enabled)
                    : context.ToolGateway,
                TimeSpan.FromSeconds(options.TimeoutSeconds), logger, context.RunId.ToString(), cancellationToken);
            if (bridge is not null) environment[BridgeTokenVariable] = bridge.Token;
            var endpoint = bridge?.Endpoint.ToString();

            switch (kind)
            {
                case AgentExecutionKinds.ClaudeCode:
                {
                    var mcp = Path.Combine(attempt, "mcp.json");
                    var prompt = Path.Combine(attempt, "system-prompt.md");
                    var servers = new Dictionary<string, object?>();
                    if (endpoint is not null)
                        servers[CliToolBridge.ServerName] = new Dictionary<string, object?>
                        {
                            ["type"] = "http",
                            ["url"] = endpoint,
                            ["headers"] = new Dictionary<string, string> { ["Authorization"] = "Bearer ${" + BridgeTokenVariable + "}" }
                        };
                    File.WriteAllText(mcp, JsonSerializer.Serialize(new Dictionary<string, object?> { ["mcpServers"] = servers }));
                    File.WriteAllText(prompt, systemPrompt);
                    // The provider the CLI talks to and its settings: only the documented variables of ClaudeCodeEnvironment, none of
                    // which is one Lari sets itself (the home, the bridge token, the config directory).
                    var resolved = connection.ClaudeCode.Clone();
                    resolved.SecretAccessKey = await ResolveSecretAsync(context.Request.TenantId, resolved.SecretAccessKey, cancellationToken);
                    resolved.SessionToken = await ResolveSecretAsync(context.Request.TenantId, resolved.SessionToken, cancellationToken);
                    resolved.SecretCustomHeaders = await ResolveSecretAsync(context.Request.TenantId, resolved.SecretCustomHeaders, cancellationToken);
                    var claudeSettings = ClaudeCodeEnvironment.Apply(
                        resolved, await TenantValuesAsync(context.Request.TenantId, connection.ClaudeCode, cancellationToken),
                        ClaudeCodeHints(context.Agent), connection.Models);
                    foreach (var pair in ClaudeCodeEnvironment.Build(connection.Provider, claudeSettings, baseUrl, credential).Variables)
                        environment[pair.Key] = pair.Value;
                    environment["CLAUDE_CONFIG_DIR"] = Path.Combine(home, ".claude");
                    var claudeArguments = CliArguments.Create(kind, selection.Model, mcp, prompt).ToList();
                    if (persistent) claudeArguments.Remove("--no-session-persistence");
                    if (resuming) claudeArguments.AddRange(["--resume", lease!.Record.ExternalId!]);
                    // Non-interactive mode cannot ask, so only the bridge's tools are pre-approved.
                    if (endpoint is not null) claudeArguments.AddRange(["--allowedTools", "mcp__" + CliToolBridge.ServerName]);
                    if (outputSchema is not null) claudeArguments.AddRange(["--json-schema", profile.OutputSchema!]);
                    var maxBudgetUsd = profile.MaxBudgetUsd;
                    if (selection.Profile.CapFromBudget && context.Usage?.HeadroomUsd is { } usdLeft && usdLeft > 0)
                        maxBudgetUsd = maxBudgetUsd > 0 ? Math.Min(maxBudgetUsd, usdLeft) : usdLeft;
                    if (maxBudgetUsd > 0)
                        claudeArguments.AddRange(["--max-budget-usd", maxBudgetUsd.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                    arguments = claudeArguments;
                    break;
                }
                case AgentExecutionKinds.Codex:
                {
                    var codexHome = Path.Combine(home, ".codex");
                    Directory.CreateDirectory(codexHome);
                    // Top-level keys must come before any table.
                    var toml = "approval_policy = \"never\"\ncheck_for_update_on_startup = false\nsandbox_mode = \"read-only\"\n";
                    var azure = connection.Provider == "azure-openai";
                    if (azure) toml += "model_provider = \"azure\"\n";
                    else if (!string.IsNullOrWhiteSpace(baseUrl))
                        toml += $"openai_base_url = {JsonSerializer.Serialize(baseUrl)}\n";
                    // The attempt is a conversation plus the bridged tools: no shell, web, apps, plugins or sub-agents
                    // (Claude Code is started with --tools "" for the same reason), and nothing from the host
                    // environment reaches any process Codex might still start.
                    toml += "web_search = \"disabled\"\n";
                    toml += "\n[shell_environment_policy]\ninherit = \"none\"\n";
                    toml += "\n[features]\n";
                    foreach (var feature in CodexDisabledFeatures) toml += feature + " = false\n";
                    toml += "\n[analytics]\nenabled = false\n";
                    if (azure)
                        // Azure OpenAI: deployment-scoped endpoint, api-key from its own variable, Responses wire API.
                        toml += "\n[model_providers.azure]\nname = \"Azure OpenAI\"\n"
                            + $"base_url = {JsonSerializer.Serialize(baseUrl)}\n"
                            + "env_key = \"AZURE_OPENAI_API_KEY\"\nenv_http_headers = { api-key = \"AZURE_OPENAI_API_KEY\" }\nwire_api = \"responses\"\n"
                            + $"query_params = {{ api-version = {JsonSerializer.Serialize(string.IsNullOrWhiteSpace(connection.ApiVersion) ? "2025-04-01-preview" : connection.ApiVersion)} }}\n";
                    if (endpoint is not null)
                        // Non-interactive mode cannot ask, and under approval_policy "never" Codex refuses any MCP call that
                        // would need approval. The bridge only offers read-only tools the runtime already authorised.
                        toml += $"\n[mcp_servers.{CliToolBridge.ServerName}]\nurl = \"{endpoint}\"\nbearer_token_env_var = \"{BridgeTokenVariable}\"\ndefault_tools_approval_mode = \"approve\"\n"
                            // A delegated agent can run for minutes; Codex otherwise gives up on a tool call after its default.
                            + (context.Usage is { DelegationLimit: > 0 } ? $"tool_timeout_sec = {Math.Max(60, options.TimeoutSeconds)}\n" : string.Empty);
                    File.WriteAllText(Path.Combine(codexHome, "config.toml"), toml);
                    File.WriteAllText(Path.Combine(workspace, "AGENTS.md"), systemPrompt);
                    environment["CODEX_HOME"] = codexHome;
                    environment[azure ? "AZURE_OPENAI_API_KEY" : "CODEX_API_KEY"] = credential!;
                    var codexArguments = CliArguments.Create(kind, selection.Model).ToList();
                    // A persistent session must be written to disk; the read-only sandbox then comes from config.toml, because
                    // `exec resume` has no --sandbox option.
                    if (persistent) codexArguments.Remove("--ephemeral");
                    if (resuming)
                    {
                        var at = codexArguments.IndexOf("--sandbox");
                        codexArguments.RemoveRange(at, 2);
                        codexArguments.Insert(1, "resume");
                        codexArguments.InsertRange(codexArguments.Count - 1, [lease!.Record.ExternalId!]);
                    }
                    // The generated workspace is not a Git repository.
                    codexArguments.Insert(codexArguments.Count - (resuming ? 2 : 1), "--skip-git-repo-check");
                    if (outputSchema is not null)
                    {
                        var schemaFile = Path.Combine(attempt, "output-schema.json");
                        File.WriteAllText(schemaFile, profile.OutputSchema!);
                        codexArguments.InsertRange(codexArguments.Count - 1, ["--output-schema", schemaFile]);
                    }
                    arguments = codexArguments;
                    break;
                }
                default: // OpenCode
                {
                    // A generic OpenAI-compatible (chat completions) endpoint is declared as a custom provider that uses the
                    // AI SDK package OpenCode bundles; the key reaches it through an environment reference, not the file.
                    var custom = connection.Provider == "openai-compatible";
                    var providerId = custom ? "custom" : connection.Provider;
                    var config = new Dictionary<string, object?>
                    {
                        ["$schema"] = "https://opencode.ai/config.json",
                        ["enabled_providers"] = new[] { providerId },
                        ["autoupdate"] = false,
                        ["share"] = "disabled"
                    };
                    // OpenCode 2.x: every built-in action (shell, edit, read, web, sub-agents, ...) is denied and, when the
                    // bridge is present, only its tools are allowed (named lari_<tool>). Denying "execute" keeps them as
                    // direct tools instead of behind Code Mode.
                    // Denying "read" outright makes OpenCode's Zen gateway answer every request with a bogus "free usage limit"
                    // error (observed on 2.3.0), so reading is allowed only for the generated instructions file.
                    var permissions = new List<object> { Permission("*", "deny"), Permission("read", "allow", "*/AGENTS.md") };
                    if (endpoint is not null)
                    {
                        permissions.Add(Permission(CliToolBridge.ServerName + "_*", "allow"));
                        config["mcp"] = new Dictionary<string, object?>
                        {
                            ["servers"] = new Dictionary<string, object?>
                            {
                                [CliToolBridge.ServerName] = new Dictionary<string, object?>
                                {
                                    ["type"] = "remote",
                                    ["url"] = endpoint,
                                    ["oauth"] = false,
                                    ["headers"] = new Dictionary<string, string> { ["Authorization"] = "Bearer {env:" + BridgeTokenVariable + "}" }
                                }
                            }
                        };
                    }
                    config["permissions"] = permissions;
                    if (custom)
                        config["provider"] = new Dictionary<string, object?>
                        {
                            [providerId] = new Dictionary<string, object?>
                            {
                                ["npm"] = "@ai-sdk/openai-compatible",
                                ["name"] = "Custom",
                                ["options"] = new Dictionary<string, object?>
                                {
                                    ["baseURL"] = baseUrl,
                                    ["apiKey"] = "{env:LARI_PROVIDER_API_KEY}"
                                },
                                ["models"] = new Dictionary<string, object?> { [selection.Model] = new Dictionary<string, object?>() }
                            }
                        };
                    else if (!string.IsNullOrWhiteSpace(baseUrl))
                        config["provider"] = new Dictionary<string, object?>
                        {
                            [connection.Provider] = new Dictionary<string, object?>
                            {
                                ["options"] = new Dictionary<string, object?> { ["baseURL"] = baseUrl }
                            }
                        };
                    File.WriteAllText(Path.Combine(workspace, "opencode.json"), JsonSerializer.Serialize(config));
                    File.WriteAllText(Path.Combine(workspace, "AGENTS.md"), systemPrompt);
                    environment[OpenCodeKeyVariable(connection.Provider)] = credential!;
                    environment["XDG_CONFIG_HOME"] = Path.Combine(home, ".config");
                    environment["XDG_DATA_HOME"] = Path.Combine(home, ".local", "share");
                    environment["XDG_STATE_HOME"] = Path.Combine(home, ".local", "state");
                    arguments = CliArguments.Create(kind, $"{providerId}/{selection.Model}");
                    break;
                }
            }

            // A resumed session already holds the earlier turns, so only the new one is sent.
            var input = CliConversationFormatter.Format(
                resuming ? context with { History = Array.Empty<Lari.AI.Core.Conversations.Domain.ChatMessageRecord>() } : context,
                options.MaxContextCharacters);
            var ttl = TimeSpan.FromMinutes(profile.Resume.TtlMinutes);
            var nextCursor = CliHistoryCursor.Next(context.History, context.Request.Input);
            var collectsArtifacts = profile.Artifacts.Enabled && files is not null;
            return new CliExecutionPlan(
                profile.Executable, arguments, workspace, environment, input, TimeSpan.FromSeconds(options.TimeoutSeconds))
            {
                OutputSchema = outputSchema,
                Attachments = staged,
                Resumed = resuming,
                Completed = persistent || collectsArtifacts ? async (externalId, succeeded) =>
                {
                    // Only an attempt that finished its answer keeps what it wrote: a failed, cancelled or paused one stores nothing.
                    if (collectsArtifacts && succeeded && context.Usage?.Pause is null)
                    {
                        // A problem while collecting must not fail a run that already succeeded, or skip its session commit below.
                        try
                        {
                            var collected = await CliArtifactCollector.CollectAsync(
                                files!, profile.Artifacts, workspace, context.Request.TenantId, context.Request.UserId,
                                context.Request.SessionId, CancellationToken.None);
                            context.Usage?.SetProducedArtifacts(collected.Files, collected.Skipped);
                        }
                        catch (Exception ex)
                        {
                            if (logger is not null) Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, ex, "Collecting the attempt's artifacts failed.");
                        }
                        CliArtifactCollector.Clear(workspace);
                    }
                    if (!persistent) return;
                    if (succeeded && externalId is not null)
                        await sessions!.CommitAsync(lease!.Record.Id, externalId, nextCursor, ttl, CancellationToken.None);
                    else
                        // An attempt that did not finish cleanly may have left the external session half-written.
                        foreach (var gone in await sessions!.DiscardAsync(lease!.Record.Id, CancellationToken.None))
                            CliSessionVault.Delete(CliSessionVault.SessionDirectory(options, gone));
                } : null,
                Cleanup = async () =>
                {
                    // The directory is handled even when a listener cannot be disposed.
                    try
                    {
                        try { if (bridge is not null) await bridge.DisposeAsync(); }
                        finally { if (gateway is not null) await gateway.DisposeAsync(); }
                    }
                    finally
                    {
                        if (!persistent) TryDelete(attempt);
                        else if (vault is not null && Directory.Exists(attempt))
                        {
                            // Nothing readable is left on disk between attempts.
                            try { vault.Seal(attempt, lease!.Record.Id); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                CliSessionVault.Delete(attempt);
                                await sessions!.DiscardAsync(lease!.Record.Id, CancellationToken.None);
                            }
                        }
                    }
                }
            };
        }
        catch
        {
            if (bridge is not null) await bridge.DisposeAsync();
            if (gateway is not null) await gateway.DisposeAsync();
            if (persistent)
            {
                foreach (var gone in await sessions!.DiscardAsync(lease!.Record.Id, CancellationToken.None))
                    CliSessionVault.Delete(CliSessionVault.SessionDirectory(options, gone));
            }
            else TryDelete(attempt);
            throw;
        }
    }

    /// <summary>
    /// A connection's key: the value as written, <c>secret:&lt;key&gt;</c> (a tenant secret), or <c>provider:&lt;module&gt;</c>, the <c>ApiKey</c> of that
    /// provider module for the tenant, resolved as the module's chat client does (host configuration, then the tenant's stored value). When the module
    /// has no key the attempt fails with a message that names the module, never a value.
    /// </summary>
    private async ValueTask<string?> ResolveApiKeyAsync(string tenantId, string? value, CancellationToken cancellationToken)
    {
        if (!ClaudeCodeEnvironment.IsProviderReference(value)) return await ResolveSecretAsync(tenantId, value, cancellationToken);
        var module = ClaudeCodeEnvironment.ProviderReferenceModule(value)!;
        IReadOnlyDictionary<string, string> resolved;
        try
        {
            var descriptor = moduleRegistry?.ListRegistered().FirstOrDefault(item => item.Name.Equals(module, StringComparison.OrdinalIgnoreCase));
            resolved = await Lari.AI.Runtime.Modules.Application.ModuleParameterResolver.ResolveAsync(
                descriptor, tenantId, module, tenantSettings, configuration, encryption, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            if (logger is not null) Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, "The {Module} provider module key could not be read for the CLI profile.", module);
            throw new LariException(LariErrorCategory.Unauthorized, $"The {module} provider module key could not be read; set it again under Admin > Modules.");
        }

        if (resolved.TryGetValue("ApiKey", out var key) && !string.IsNullOrWhiteSpace(key)) return key;
        throw new LariException(LariErrorCategory.Unauthorized, $"The {module} provider module has no ApiKey configured for this tenant; set it under Admin > Modules.");
    }

    /// <summary>The value itself, or for <c>secret:&lt;key&gt;</c> the tenant secret it names. A failure names the key, never a value.</summary>
    private async ValueTask<string?> ResolveSecretAsync(string tenantId, string? value, CancellationToken cancellationToken)
    {
        if (!ClaudeCodeEnvironment.IsSecretReference(value)) return value;
        var key = ClaudeCodeEnvironment.SecretReferenceKey(value)!;
        if (secrets is null || !secrets.IsAvailable)
            throw new LariException(LariErrorCategory.Unauthorized, "A secret referenced by the profile cannot be read: no secret store is configured.");
        try { return await secrets.ResolveAsync(tenantId, key, cancellationToken); }
        catch (InvalidOperationException ex)
        {
            if (logger is not null) Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, "A secret referenced by the CLI profile could not be read: {Reason}", ex.Message);
            throw new LariException(LariErrorCategory.Unauthorized, "A secret referenced by the profile could not be read.");
        }
    }

    /// <summary>
    /// The tenant's saved values of the <c>claude-code</c> module, only when the connection opened at least one setting to tenants.
    /// Secret values and names the connection did not open are never read into the result.
    /// </summary>
    private async ValueTask<IReadOnlyDictionary<string, string>?> TenantValuesAsync(
        string tenantId, CliClaudeCodeSettings settings, CancellationToken cancellationToken)
    {
        if (tenantSettings is null || settings.TenantOverridable.Count == 0) return null;
        var values = await tenantSettings.ListAsync(tenantId, ClaudeCodeEnvironment.ModuleName, cancellationToken);
        return values.Where(value => !value.IsSecret && settings.TenantOverridable.Contains(value.ParameterName, StringComparer.Ordinal))
            .ToDictionary(value => value.ParameterName, value => value.Value, StringComparer.Ordinal);
    }

    /// <summary>What the agent (written by the tenant) asks for: its reasoning effort and output ceiling. Only used for settings the host opened.</summary>
    private static ClaudeCodeAgentHints ClaudeCodeHints(AgentDefinition agent) => new(
        agent.ReasoningEffort switch
        {
            Microsoft.Extensions.AI.ReasoningEffort.Low => "low",
            Microsoft.Extensions.AI.ReasoningEffort.Medium => "medium",
            Microsoft.Extensions.AI.ReasoningEffort.High => "high",
            Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh => "xhigh",
            _ => null
        },
        agent.MaxOutputTokens is > 0 ? agent.MaxOutputTokens : null);

    private static Dictionary<string, string> Permission(string action, string effect, string resource = "*") =>
        new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect };

    private static Dictionary<string, string> BaseEnvironment(string home, string temp)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in InheritedEnvironment)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) environment[name] = value;
        environment["HOME"] = home;
        environment["USERPROFILE"] = home;
        environment["APPDATA"] = Path.Combine(home, "AppData", "Roaming");
        environment["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local");
        environment["TEMP"] = temp;
        environment["TMP"] = temp;
        environment["TMPDIR"] = temp;
        environment["NO_COLOR"] = "1";
        environment["CI"] = "1";
        // Headless attempts never need update checks, feedback surveys or telemetry, and must not reach out for them.
        environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
        environment["DISABLE_TELEMETRY"] = "1";
        environment["DISABLE_ERROR_REPORTING"] = "1";
        environment["DO_NOT_TRACK"] = "1";
        // The CLI's own memory writes files in its home and tells the model to use editors that are denied here; durable memory is the host's.
        environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
        return environment;
    }

    private static string OpenCodeKeyVariable(string provider) => provider switch
    {
        "anthropic" => "ANTHROPIC_API_KEY",
        "openai" => "OPENAI_API_KEY",
        "openrouter" => "OPENROUTER_API_KEY",
        "opencode" => "OPENCODE_API_KEY",
        "openai-compatible" => "LARI_PROVIDER_API_KEY",
        _ => throw new LariException(LariErrorCategory.InvalidRequest, "The provider is not supported by this execution type.")
    };

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

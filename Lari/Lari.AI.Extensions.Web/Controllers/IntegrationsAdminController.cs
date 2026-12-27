using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Tenant-scoped administration of integrations at <c>api/admin/integrations</c>: managed HTTP API tools
/// (<c>api-tools</c>) and MCP servers (<c>mcp-servers</c>, including their tools and the OAuth sign-in flow).
/// Requires the <c>lari.integrations.manage</c> permission policy and a tenant claim (<c>401</c> without one, via
/// <see cref="RequireIntegrationTenantIdActionFilter"/>). Anything that carries or binds a tenant secret, or
/// changes where such an integration connects, additionally requires <c>lari.secrets.manage</c> (<c>403
/// permission_required</c>). Responses mask header values and environment variables.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.IntegrationsManage)]
[TypeFilter(typeof(RequireIntegrationTenantIdActionFilter))]
[Route("api/admin/integrations")]
public sealed class IntegrationsAdminController : ControllerBase
{
    private readonly IIntegrationCatalogStore _catalog;
    private readonly IIntegrationManagementService _management;
    // Admin test endpoint: runs outside the tool-call pipeline on purpose (no run, no agent).
    private readonly ManagedToolInvoker _invoker;
    private readonly IntegrationCredentialMigrator? _credentialMigrator;
    private readonly McpOAuthFlowService? _oauth;
    private readonly IMcpOAuthStore? _oauthStore;

    // A tool or server that carries a secret, or a request that binds one, needs lari.secrets.manage as well (see SecretBindingGuard).
    private IActionResult SecretsRequired(string because)
        => AccessResponses.PermissionRequired(LariPermissions.SecretsManage, because);

    private const string BindingBecause = "Binding a tenant secret to an integration, or changing where an integration that carries a secret connects, also requires it, because the secret is sent to that endpoint.";
    private const string UseBecause = "Testing or discovering an integration that carries a secret also requires it, because the secret is sent to the integration's endpoint.";

    /// <summary>Creates the controller.</summary>
    /// <param name="catalog">Read access to the tenant's API tools and MCP servers, and deletion.</param>
    /// <param name="management">Validates and persists creates and updates, and runs MCP tool discovery.</param>
    /// <param name="invoker">Runs a managed API tool directly for the test endpoint, outside any agent
    /// run.</param>
    /// <param name="credentialMigrator">When present, legacy raw credential headers are moved to secrets the
    /// first time the tenant's tools or servers are listed.</param>
    /// <param name="oauth">The MCP OAuth flow service; when <see langword="null"/> or disabled, the OAuth routes
    /// answer <c>404</c>.</param>
    /// <param name="oauthStore">Reads the OAuth connection state shown in server views; used only when OAuth is
    /// enabled.</param>
    public IntegrationsAdminController(
        IIntegrationCatalogStore catalog,
        IIntegrationManagementService management,
        ManagedToolInvoker invoker,
        IntegrationCredentialMigrator? credentialMigrator = null,
        McpOAuthFlowService? oauth = null,
        IMcpOAuthStore? oauthStore = null)
    {
        _oauth = oauth;
        _oauthStore = oauthStore;
        _credentialMigrator = credentialMigrator;
        _catalog = catalog;
        _management = management;
        _invoker = invoker;
    }

    /// <summary>
    /// <c>GET api/admin/integrations/api-tools</c>. Lists the tenant's managed API tools with header values
    /// masked, migrating legacy credential headers to secrets first when a migrator is wired.
    /// </summary>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>200</c> with the masked tools.</returns>
    [HttpGet("api-tools")]
    public async Task<IActionResult> ListApiTools(
        CancellationToken cancellationToken)
    {
        if (_credentialMigrator is not null)
        {
            // Legacy tools that still hold a raw credential header are moved to secrets the first time they are listed.
            await _credentialMigrator.MigrateTenantAsync(TenantId, cancellationToken);
        }

        return Ok((await _catalog.ListApiToolsAsync(TenantId, cancellationToken))
            .Select(ApiToolHeaderMasking.MaskHeaders));
    }

    /// <summary>
    /// <c>POST api/admin/integrations/api-tools</c>. Creates a managed API tool. The timeout is clamped by the
    /// service to 1-120 seconds; the content type defaults to <c>application/json</c>; the execution mode
    /// defaults to <c>Inline</c>.
    /// </summary>
    /// <param name="request">The tool definition.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>201</c> with the masked tool; <c>400</c> when validation fails; <c>403</c>
    /// (<c>permission_required</c>) when the secrets permission is needed and missing (a request that binds a
    /// secret).</returns>
    [HttpPost("api-tools")]
    public async Task<IActionResult> CreateApiTool(
        [FromBody] SaveApiToolRequest request,
        CancellationToken cancellationToken)
    {
        if (SecretBindingGuard.RequiresSecretsPermission(request.ToCommand(), existing: null) && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return SecretsRequired(BindingBecause);
        }

        try
        {
            var tool = await _management.CreateApiToolAsync(
                TenantId,
                request.ToCommand(),
                cancellationToken);
            return CreatedAtAction(
                nameof(ListApiTools),
                ApiToolHeaderMasking.MaskHeaders(tool));
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>PUT api/admin/integrations/api-tools/{toolId}</c>. Replaces the definition of an existing managed API
    /// tool.
    /// </summary>
    /// <param name="toolId">Id of the managed API tool, from the route.</param>
    /// <param name="request">The new definition; <c>Annotation</c> and <c>ExecutionMode</c> keep the stored
    /// values when omitted.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>200</c> with the masked tool; <c>404</c> when it does not exist; <c>400</c> when validation
    /// fails; <c>403</c> (<c>permission_required</c>) when the secrets permission is needed and
    /// missing.</returns>
    [HttpPut("api-tools/{toolId:guid}")]
    public async Task<IActionResult> UpdateApiTool(
        Guid toolId,
        [FromBody] SaveApiToolRequest request,
        CancellationToken cancellationToken)
    {
        if (!SecretBindingGuard.MaySeeSecrets(User)
            && SecretBindingGuard.RequiresSecretsPermission(
                request.ToCommand(),
                await _catalog.GetApiToolAsync(toolId, TenantId, cancellationToken)))
        {
            return SecretsRequired(BindingBecause);
        }

        try
        {
            var tool = await _management.UpdateApiToolAsync(
                toolId,
                TenantId,
                request.ToCommand(),
                cancellationToken);
            return tool is null
                ? NotFound()
                : Ok(ApiToolHeaderMasking.MaskHeaders(tool));
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>DELETE api/admin/integrations/api-tools/{toolId}</c>. Deletes a managed API tool.</summary>
    /// <param name="toolId">Id of the managed API tool, from the route.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>204</c> when deleted; <c>404</c> when it does not exist.</returns>
    [HttpDelete("api-tools/{toolId:guid}")]
    public async Task<IActionResult> DeleteApiTool(
        Guid toolId,
        CancellationToken cancellationToken)
        => await _catalog.DeleteApiToolAsync(
            toolId,
            TenantId,
            cancellationToken)
            ? NoContent()
            : NotFound();

    /// <summary>
    /// <c>POST api/admin/integrations/api-tools/{toolId}/test</c>. Calls the tool once with the given arguments,
    /// outside the tool-call pipeline (no run, no agent, no approval). The call uses a fresh invocation id and
    /// the caller as the user.
    /// </summary>
    /// <param name="toolId">Id of the managed API tool, from the route.</param>
    /// <param name="request">Body with <c>Arguments</c>, a JSON string; <c>{}</c> when omitted.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>200</c> with the invocation result; <c>404</c> when the tool does not exist; <c>400</c> with
    /// the failure message for any exception raised while calling; <c>403</c> (<c>permission_required</c>) when
    /// the secrets permission is needed and missing when the tool carries a secret.</returns>
    [HttpPost("api-tools/{toolId:guid}/test")]
    public async Task<IActionResult> TestApiTool(
        Guid toolId,
        [FromBody] TestManagedToolRequest request,
        CancellationToken cancellationToken)
    {
        var tool = await _catalog.GetApiToolAsync(
            toolId,
            TenantId,
            cancellationToken);
        if (tool is null)
        {
            return NotFound();
        }

        if (SecretBindingGuard.Carries(tool) && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return SecretsRequired(UseBecause);
        }

        try
        {
            var result = await _invoker.InvokeAsync(
                new ToolInvocationContext(
                    Guid.CreateVersion7().ToString(),
                    tool.ExposedName,
                    request.Arguments ?? "{}",
                    AgentRunId.Create(),
                    TenantId)
                {
                    UserId = User.FindFirstValue(
                        ClaimTypes.NameIdentifier) ?? string.Empty,
                    PermissionCeiling = Lari.AI.Core.Identity.Domain.PermissionCeilings.FromPrincipal(User)
                },
                cancellationToken);
            return Ok(result);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A caller that went away is not a failed tool: the cancellation propagates. A tool that times out by itself still answers 400.
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>GET api/admin/integrations/mcp-servers</c>. Lists the tenant's MCP servers as the admin screen reads
    /// them: environment variables masked and, for servers with OAuth, the OAuth settings and (when enabled) the
    /// connection status. Never a token, code or secret value.
    /// </summary>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>200</c> with the server views.</returns>
    [HttpGet("mcp-servers")]
    public async Task<IActionResult> ListMcpServers(
        CancellationToken cancellationToken)
    {
        if (_credentialMigrator is not null)
        {
            await _credentialMigrator.MigrateTenantAsync(TenantId, cancellationToken);
        }

        return Ok(await ToServerViewsAsync(await _catalog.ListMcpServersAsync(TenantId, cancellationToken), cancellationToken));
    }

    /// <summary>
    /// <c>POST api/admin/integrations/mcp-servers</c>. Creates an MCP server definition (stdio, http or sse
    /// transport).
    /// </summary>
    /// <param name="request">The server definition.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>201</c> with the server view; <c>400</c> when validation fails; <c>403</c>
    /// (<c>permission_required</c>) when the secrets permission is needed and missing.</returns>
    [HttpPost("mcp-servers")]
    public async Task<IActionResult> CreateMcpServer(
        [FromBody] SaveMcpServerRequest request,
        CancellationToken cancellationToken)
    {
        if (SecretBindingGuard.RequiresSecretsPermission(request.ToCommand(), existing: null) && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return SecretsRequired(BindingBecause);
        }

        try
        {
            var server = await _management.CreateMcpServerAsync(
                TenantId,
                request.ToCommand(),
                cancellationToken);
            return CreatedAtAction(
                nameof(ListMcpServers),
                await ToServerViewAsync(server, cancellationToken));
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>PUT api/admin/integrations/mcp-servers/{serverId}</c>. Replaces an MCP server definition.</summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="request">The new definition.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>200</c> with the server view; <c>404</c> when it does not exist; <c>400</c> when validation
    /// fails; <c>403</c> (<c>permission_required</c>) when the secrets permission is needed and
    /// missing.</returns>
    [HttpPut("mcp-servers/{serverId:guid}")]
    public async Task<IActionResult> UpdateMcpServer(
        Guid serverId,
        [FromBody] SaveMcpServerRequest request,
        CancellationToken cancellationToken)
    {
        if (!SecretBindingGuard.MaySeeSecrets(User)
            && SecretBindingGuard.RequiresSecretsPermission(
                request.ToCommand(),
                (await _catalog.ListMcpServersAsync(TenantId, cancellationToken)).FirstOrDefault(candidate => candidate.Id == serverId)))
        {
            return SecretsRequired(BindingBecause);
        }

        try
        {
            var server = await _management.UpdateMcpServerAsync(
                serverId,
                TenantId,
                request.ToCommand(),
                cancellationToken);
            return server is null
                ? NotFound()
                : Ok(await ToServerViewAsync(server, cancellationToken));
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>DELETE api/admin/integrations/mcp-servers/{serverId}</c>. Deletes an MCP server. When the server uses
    /// OAuth, its tokens are first revoked (best effort) and removed together with pending sign-in attempts.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>204</c> when deleted; <c>404</c> when it does not exist.</returns>
    [HttpDelete("mcp-servers/{serverId:guid}")]
    public async Task<IActionResult> DeleteMcpServer(
        Guid serverId,
        CancellationToken cancellationToken)
    {
        if (_oauth is not null)
        {
            // Best effort revoke plus removal of the tokens and the pending attempts before the definition goes.
            var existing = (await _catalog.ListMcpServersAsync(TenantId, cancellationToken)).FirstOrDefault(server => server.Id == serverId);
            if (existing?.OAuth is not null)
            {
                await _oauth.CleanupServerAsync(TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), existing, cancellationToken);
            }
        }

        return await _catalog.DeleteMcpServerAsync(serverId, TenantId, cancellationToken)
            ? NoContent()
            : NotFound();
    }

    /// <summary>
    /// <c>POST api/admin/integrations/mcp-servers/{serverId}/discover</c>. Connects to the MCP server and
    /// refreshes its tool list.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>200</c> with the server view; <c>404</c> when the server is unknown; <c>400</c> with the
    /// message for any other failure (for example the server cannot be reached); <c>403</c>
    /// (<c>permission_required</c>) when the secrets permission is needed and missing when the server carries a
    /// secret.</returns>
    [HttpPost("mcp-servers/{serverId:guid}/discover")]
    public async Task<IActionResult> DiscoverMcpTools(
        Guid serverId,
        CancellationToken cancellationToken)
    {
        if (!SecretBindingGuard.MaySeeSecrets(User)
            && (await _catalog.ListMcpServersAsync(TenantId, cancellationToken)).FirstOrDefault(candidate => candidate.Id == serverId) is { } carrier
            && SecretBindingGuard.Carries(carrier))
        {
            return SecretsRequired(UseBecause);
        }

        try
        {
            var server = await _management.DiscoverMcpToolsAsync(
                serverId,
                TenantId,
                UserId,
                cancellationToken);
            return Ok(await ToServerViewAsync(server, cancellationToken));
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>PUT api/admin/integrations/mcp-servers/{serverId}/tools/{exposedToolName}</c>. Changes the policy of
    /// one discovered MCP tool: enabled flag, risk, approval, required roles and permissions, activity label and
    /// execution mode.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="exposedToolName">Exposed name of the tool, from the route.</param>
    /// <param name="request">The new tool policy.</param>
    /// <param name="cancellationToken">Cancels the store and service calls.</param>
    /// <returns><c>200</c> with the server view; <c>404</c> when the server or tool is unknown; <c>400</c> on
    /// invalid arguments.</returns>
    [HttpPut("mcp-servers/{serverId:guid}/tools/{exposedToolName}")]
    public async Task<IActionResult> UpdateMcpTool(
        Guid serverId,
        string exposedToolName,
        [FromBody] UpdateManagedMcpToolRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var server = await _management.UpdateMcpToolAsync(
                serverId,
                exposedToolName,
                TenantId,
                request.ToCommand(),
                cancellationToken);
            return server is null
                ? NotFound()
                : Ok(await ToServerViewAsync(server, cancellationToken));
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    // ---- OAuth sign-in of remote MCP servers (behind the operator switch; 404 while it is off) ------------------------------

    /// <summary>
    /// <c>GET api/admin/integrations/mcp-servers/{serverId}/oauth</c>. Reports the OAuth connection status of the
    /// server. When the OAuth switch is off or the service is not wired the route answers <c>404</c>; OAuth
    /// failures (<c>McpOAuthException</c>, invalid arguments) answer <c>400</c> with a message.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="cancellationToken">Cancels the service call.</param>
    /// <returns><c>200</c> with the status view.</returns>
    [HttpGet("mcp-servers/{serverId:guid}/oauth")]
    public Task<IActionResult> GetMcpOAuthStatus(Guid serverId, CancellationToken cancellationToken)
        => RunOAuthAsync(async flow => Ok(await flow.GetStatusAsync(TenantId, serverId, UserId, cancellationToken)));

    /// <summary>
    /// <c>POST api/admin/integrations/mcp-servers/{serverId}/oauth/preview</c>. Previews the sign-in (what would
    /// be requested) without starting it. When the OAuth switch is off or the service is not wired the route
    /// answers <c>404</c>; OAuth failures (<c>McpOAuthException</c>, invalid arguments) answer <c>400</c> with a
    /// message.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="request">Optional body with <c>Scopes</c>; omitted keeps the scopes saved on the
    /// server.</param>
    /// <param name="cancellationToken">Cancels the service call.</param>
    /// <returns><c>200</c> with the preview result.</returns>
    [HttpPost("mcp-servers/{serverId:guid}/oauth/preview")]
    public Task<IActionResult> PreviewMcpOAuth(
        Guid serverId, [FromBody] McpOAuthScopesRequest? request, CancellationToken cancellationToken)
        => RunOAuthAsync(async flow => Ok(await flow.PreviewAsync(TenantId, serverId, request?.Scopes, cancellationToken)));

    /// <summary>
    /// <c>POST api/admin/integrations/mcp-servers/{serverId}/oauth/authorize</c>. Starts the sign-in for the
    /// calling user and returns the authorization to open. When the OAuth switch is off or the service is not
    /// wired the route answers <c>404</c>; OAuth failures (<c>McpOAuthException</c>, invalid arguments) answer
    /// <c>400</c> with a message.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="request">Optional body with <c>Scopes</c>; omitted keeps the scopes saved on the
    /// server.</param>
    /// <param name="cancellationToken">Cancels the service call.</param>
    /// <returns><c>200</c> with the authorization result; additionally <c>401</c> when the caller has no user id
    /// claim.</returns>
    [HttpPost("mcp-servers/{serverId:guid}/oauth/authorize")]
    public Task<IActionResult> AuthorizeMcpOAuth(
        Guid serverId, [FromBody] McpOAuthScopesRequest? request, CancellationToken cancellationToken)
        => RunOAuthAsync(async flow =>
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Unauthorized();
            }

            return Ok(await flow.AuthorizeAsync(TenantId, userId, serverId, request?.Scopes, cancellationToken));
        });

    // The console callback page posts here. The server-less route serves a page that cannot know the server (the attempt is found by
    // the state); the server route also checks that the attempt belongs to that server.
    /// <summary>
    /// <c>POST api/admin/integrations/mcp-servers/oauth/callback</c>. Completes a sign-in from the console
    /// callback page; the attempt is found by its <c>state</c> alone because this page cannot know the server.
    /// When the OAuth switch is off or the service is not wired the route answers <c>404</c>; OAuth failures
    /// (<c>McpOAuthException</c>, invalid arguments) answer <c>400</c> with a message.
    /// </summary>
    /// <param name="request">The code and state, or the error and state, posted by the callback page.</param>
    /// <param name="cancellationToken">Cancels the service call.</param>
    /// <returns><c>200</c> with the status view; additionally <c>401</c> when the caller has no user id
    /// claim.</returns>
    [HttpPost("mcp-servers/oauth/callback")]
    public Task<IActionResult> CompleteMcpOAuth(
        [FromBody] McpOAuthCallbackBody request, CancellationToken cancellationToken)
        => CompleteMcpOAuthCoreAsync(null, request, cancellationToken);

    /// <summary>
    /// <c>POST api/admin/integrations/mcp-servers/{serverId}/oauth/callback</c>. Like the server-less callback
    /// route, but also checks that the attempt belongs to that server. When the OAuth switch is off or the
    /// service is not wired the route answers <c>404</c>; OAuth failures (<c>McpOAuthException</c>, invalid
    /// arguments) answer <c>400</c> with a message.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="request">The code and state, or the error and state, posted by the callback page.</param>
    /// <param name="cancellationToken">Cancels the service call.</param>
    /// <returns><c>200</c> with the status view; additionally <c>401</c> when the caller has no user id
    /// claim.</returns>
    [HttpPost("mcp-servers/{serverId:guid}/oauth/callback")]
    public Task<IActionResult> CompleteMcpOAuthForServer(
        Guid serverId, [FromBody] McpOAuthCallbackBody request, CancellationToken cancellationToken)
        => CompleteMcpOAuthCoreAsync(serverId, request, cancellationToken);

    /// <summary>
    /// <c>POST api/admin/integrations/mcp-servers/{serverId}/oauth/disconnect</c>. Disconnects the calling user's
    /// OAuth connection to the server. When the OAuth switch is off or the service is not wired the route answers
    /// <c>404</c>; OAuth failures (<c>McpOAuthException</c>, invalid arguments) answer <c>400</c> with a message.
    /// </summary>
    /// <param name="serverId">Id of the managed MCP server, from the route.</param>
    /// <param name="cancellationToken">Cancels the service call.</param>
    /// <returns><c>200</c> with the status view; additionally <c>401</c> when the caller has no user id
    /// claim.</returns>
    [HttpPost("mcp-servers/{serverId:guid}/oauth/disconnect")]
    public Task<IActionResult> DisconnectMcpOAuth(Guid serverId, CancellationToken cancellationToken)
        => RunOAuthAsync(async flow =>
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Unauthorized();
            }

            return Ok(await flow.DisconnectAsync(TenantId, userId, serverId, cancellationToken));
        });

    private Task<IActionResult> CompleteMcpOAuthCoreAsync(Guid? serverId, McpOAuthCallbackBody? request, CancellationToken cancellationToken)
        => RunOAuthAsync(async flow =>
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId))
            {
                return Unauthorized();
            }

            var callback = new McpOAuthCallbackRequest(request?.Code, request?.State, request?.Iss, request?.Error, request?.ErrorDescription);
            return Ok(await flow.CompleteAsync(TenantId, userId, callback, serverId, cancellationToken));
        });

    private async Task<IActionResult> RunOAuthAsync(Func<McpOAuthFlowService, Task<IActionResult>> action)
    {
        if (_oauth is null || !_oauth.Enabled)
        {
            return NotFound();
        }

        try
        {
            return await action(_oauth);
        }
        catch (McpOAuthDisabledException)
        {
            return NotFound();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception exception)
            when (exception is McpOAuthException or ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions ViewJson = CreateViewJson();

    private static System.Text.Json.JsonSerializerOptions CreateViewJson()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        return options;
    }

    // The server as the admin screen reads it: masked, with the OAuth settings (never a token, code or secret value) and, when the
    // switch is on, the connection status.
    private async Task<object?> ToServerViewAsync(McpServerRecord server, CancellationToken cancellationToken)
    {
        var masked = McpEnvironmentVariableMasking.Mask(server);
        if (server.OAuth is null)
        {
            // A server without OAuth keeps the record as it was (nothing about the sign-in to add).
            return masked;
        }

        var node = System.Text.Json.JsonSerializer.SerializeToNode(masked, ViewJson);
        if (node is not System.Text.Json.Nodes.JsonObject json)
        {
            return node;
        }

        json.Remove("oauth");
        if (server.OAuth is { } settings)
        {
            json["oauth"] = new System.Text.Json.Nodes.JsonObject
            {
                ["clientId"] = settings.ClientId,
                ["clientSecretKey"] = settings.ClientSecretKey,
                ["scopes"] = settings.Scopes,
                ["registration"] = settings.Registration == McpOAuthRegistrationMode.PreRegistered ? "preRegistered" : "auto",
                ["connectionMode"] = McpOAuthTokenService.IsPerUser(server) ? "user" : "tenant"
            };
            if (_oauth is { Enabled: true })
            {
                var view = McpOAuthFlowService.ToView(
                    server,
                    McpOAuthTokenService.SubjectFor(server, TenantId, UserId) is { } subject
                        ? await _oauthStore!.GetConnectionAsync(TenantId, server.Id, subject, cancellationToken)
                        : null);
                json["oauthStatus"] = System.Text.Json.JsonSerializer.SerializeToNode(view, ViewJson);
            }
        }

        return json;
    }

    private async Task<List<object?>> ToServerViewsAsync(IEnumerable<McpServerRecord> servers, CancellationToken cancellationToken)
    {
        var result = new List<object?>();
        foreach (var server in servers)
        {
            result.Add(await ToServerViewAsync(server, cancellationToken));
        }

        return result;
    }

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);
}

/// <summary>Optional scopes to ask for in the review and authorize steps (omitted: the scopes saved on the server).</summary>
public sealed record McpOAuthScopesRequest(string? Scopes);

/// <summary>What the console callback page posts: a code and a state, or an error and a state. It is never logged.</summary>
public sealed record McpOAuthCallbackBody(string? Code, string? State, string? Iss, string? Error, string? ErrorDescription);

/// <summary>The OAuth sign-in settings of a remote MCP server in a save request: an optional pre-registered client and scopes.</summary>
public sealed record McpOAuthRequest(string? ClientId, string? ClientSecretKey, string? Scopes)
{
    /// <summary>
    /// <c>tenant</c> (one connection made by an administrator, the default) or <c>user</c> (each user connects their own
    /// account). Omitted on update keeps the stored mode.
    /// </summary>
    public string? ConnectionMode { get; init; }

    // An unknown word becomes a value the service refuses, so it is a 400 and never silently the shared connection.
    internal McpOAuthConnectionMode? ParsedConnectionMode => ConnectionMode?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "tenant" => McpOAuthConnectionMode.Tenant,
        "user" => McpOAuthConnectionMode.User,
        _ => (McpOAuthConnectionMode)(-1)
    };
}

/// <summary>
/// Prevents integration administration from using a shared/default tenant
/// when the host's authenticated administrator has no tenant claim.
/// </summary>
public sealed class RequireIntegrationTenantIdActionFilter : IAsyncActionFilter
{
    /// <summary><inheritdoc/></summary>
    public async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next)
    {
        if (string.IsNullOrWhiteSpace(
                context.HttpContext.User.FindFirstValue(LariClaimTypes.TenantId)))
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        await next();
    }
}

/// <summary>
/// Request body of <c>POST api/admin/integrations/api-tools</c> and <c>PUT
/// api/admin/integrations/api-tools/{toolId}</c>: the definition of a managed HTTP API tool.
/// </summary>
/// <param name="Name">Display name; the tool's exposed name is derived from it by the service.</param>
/// <param name="Description">What the tool does, shown to the model.</param>
/// <param name="HttpMethod">HTTP method; trimmed and upper-cased.</param>
/// <param name="EndpointTemplate">Endpoint URL template using the declared parameter names.</param>
/// <param name="BodyTemplate">Optional request body template; blank means none.</param>
/// <param name="ContentType">Content type of the body; blank defaults to <c>application/json</c>.</param>
/// <param name="Headers">Fixed request headers; values are masked in responses. Credentials should use
/// <c>Authentication</c> instead.</param>
/// <param name="Parameters">Arguments the model supplies; used in the templates.</param>
/// <param name="IsEnabled">Whether agents can call the tool.</param>
/// <param name="Risk">Risk class of the tool.</param>
/// <param name="RequiresApproval">Whether a call needs an approval.</param>
/// <param name="RequiredRoles">Roles of which the caller needs at least one. Omitted, a new tool has none and an
/// update keeps the stored roles; an empty list removes them.</param>
/// <param name="RequiredPermissions">Permissions the caller needs. Omitted, a new tool requires <c>lari.tools.execute</c> and an update keeps the stored choice; an empty list opens the tool to every caller.</param>
/// <param name="TimeoutSeconds">Seconds to wait for the API; the service clamps it to 1-120.</param>
/// <param name="Authentication">Authentication by tenant secret key; the credential itself is never part of the
/// request. <see langword="null"/> for none.</param>
/// <param name="Annotation">Activity label. Omitted or <see langword="null"/> keeps the stored label on update;
/// an empty or blank string clears it.</param>
/// <param name="ExecutionMode"><c>Inline</c> or <c>Background</c>. Omitted or <see langword="null"/> keeps the
/// stored mode on update (<c>Inline</c> on create).</param>
public sealed record SaveApiToolRequest(
    string Name,
    string Description,
    string HttpMethod,
    string EndpointTemplate,
    string? BodyTemplate,
    string? ContentType,
    IReadOnlyDictionary<string, string>? Headers,
    IReadOnlyList<ApiToolParameter>? Parameters,
    bool IsEnabled,
    ToolRisk Risk,
    bool RequiresApproval,
    IReadOnlyList<string>? RequiredRoles,
    IReadOnlyList<string>? RequiredPermissions,
    int TimeoutSeconds,
    ApiToolAuthentication? Authentication = null,
    // Activity label. Omitted or <c>null</c> keeps the stored label on update; an empty or blank string clears it.
    string? Annotation = null,
    // Where a call runs: <c>Inline</c> or <c>Background</c>. Omitted or <c>null</c> keeps the stored mode on update (<c>Inline</c> on create).
    ToolExecutionMode? ExecutionMode = null)
{
    /// <summary>Converts the request to the service command.</summary>
    public SaveApiToolCommand ToCommand()
        => new(
            Name,
            Description,
            HttpMethod,
            EndpointTemplate,
            BodyTemplate,
            ContentType,
            Headers,
            Parameters,
            IsEnabled,
            Risk,
            RequiresApproval,
            RequiredRoles,
            RequiredPermissions,
            TimeoutSeconds)
        {
            Authentication = Authentication,
            Annotation = Annotation,
            ExecutionMode = ExecutionMode
        };
}

/// <summary>
/// A request to save an MCP server. <c>transport</c> is <c>stdio</c> (the default; needs <c>command</c>), <c>http</c> (MCP
/// Streamable HTTP) or <c>sse</c> (HTTP with SSE); the remote transports need <c>url</c>, take an optional
/// <c>authentication</c> (bearer or API key from a tenant secret) and reject a command, arguments, working directory and
/// environment.
/// </summary>
public sealed record SaveMcpServerRequest(
    string Name,
    string? Command,
    string? Arguments,
    string? WorkingDirectory,
    bool IsEnabled,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    IReadOnlyDictionary<string, string>? SecretEnvironmentVariables = null,
    string? Transport = null,
    string? Url = null,
    ApiToolAuthentication? Authentication = null,
    McpOAuthRequest? OAuth = null)
{
    /// <summary>
    /// Converts the request to the service command; a missing <c>Command</c> becomes an empty string, and OAuth
    /// settings use pre-registered mode when a client id is given and automatic registration otherwise.
    /// </summary>
    public SaveMcpServerCommand ToCommand()
        => new(Name, Command ?? string.Empty, Arguments, WorkingDirectory, IsEnabled)
        {
            EnvironmentVariables = EnvironmentVariables,
            SecretEnvironmentVariables = SecretEnvironmentVariables,
            Transport = Transport,
            Url = Url,
            Authentication = Authentication,
            OAuth = OAuth is null
                ? null
                : new McpOAuthSettings(
                    OAuth.ClientId,
                    OAuth.ClientSecretKey,
                    OAuth.Scopes,
                    string.IsNullOrWhiteSpace(OAuth.ClientId) ? McpOAuthRegistrationMode.Auto : McpOAuthRegistrationMode.PreRegistered)
                {
                    ConnectionMode = OAuth.ParsedConnectionMode
                }
        };
}

/// <summary>
/// Request body of <c>PUT api/admin/integrations/mcp-servers/{serverId}/tools/{exposedToolName}</c>: the policy
/// of one discovered MCP tool.
/// </summary>
/// <param name="IsEnabled">Whether agents can call the tool.</param>
/// <param name="Risk">Risk class of the tool.</param>
/// <param name="RequiresApproval">Whether a call needs an approval.</param>
/// <param name="RequiredRoles">Roles of which the caller needs at least one. Omitted keeps the stored roles; an
/// empty list removes them.</param>
/// <param name="RequiredPermissions">Permissions the caller needs. Omitted keeps the stored choice; an empty list opens the tool to every caller.</param>
/// <param name="Annotation">Activity label. Omitted or <see langword="null"/> keeps the stored label; an empty or
/// blank string clears it.</param>
/// <param name="ExecutionMode"><c>Inline</c> or <c>Background</c>. Omitted or <see langword="null"/> keeps the
/// stored mode.</param>
public sealed record UpdateManagedMcpToolRequest(
    bool IsEnabled,
    ToolRisk Risk,
    bool RequiresApproval,
    IReadOnlyList<string>? RequiredRoles,
    IReadOnlyList<string>? RequiredPermissions,
    // Activity label. Omitted or <c>null</c> keeps the stored label on update; an empty or blank string clears it.
    string? Annotation = null,
    // Where a call runs: <c>Inline</c> or <c>Background</c>. Omitted or <c>null</c> keeps the stored mode.
    ToolExecutionMode? ExecutionMode = null)
{
    /// <summary>Converts the request to the service command.</summary>
    public UpdateManagedMcpToolCommand ToCommand()
        => new(
            IsEnabled,
            Risk,
            RequiresApproval,
            RequiredRoles,
            RequiredPermissions)
        {
            Annotation = Annotation,
            ExecutionMode = ExecutionMode
        };
}

/// <summary>Request body of <c>POST api/admin/integrations/api-tools/{toolId}/test</c>.</summary>
/// <param name="Arguments">The tool arguments as a JSON string; <c>{}</c> is used when <see
/// langword="null"/>.</param>
public sealed record TestManagedToolRequest(string? Arguments);

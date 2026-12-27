using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>Body of <c>POST api/lari/runs/{runId}/fork</c>.</summary>
/// <param name="FromSequence">The event sequence the new run starts after; it must not fall inside a tool round.</param>
/// <param name="Message">A correction added as a new message; <c>null</c> to let the model go on from the step.</param>
public sealed record ForkRunRequest(long FromSequence, string? Message = null);

/// <summary>
/// Repeats a run from one of its steps. The new run has its own conversation, holding the original one up to that step, so the
/// tool results before it are reused; after it, every call that changes something asks for approval again. The original is not
/// changed. Needs <c>lari.runs.fork</c> and <c>lari.runs.execute</c>, and only the owner of a run may fork it.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/runs")]
public sealed class RunForkController(
    IAgentRunOrchestrator orchestrator,
    IAgentRegistry agentRegistry,
    IRunStore runStore,
    IRunEventBus runEventBus,
    IAgentRunEventStore eventStore,
    IChatSessionStore sessionStore,
    ILogger<RunForkController> logger,
    IChatMessageStore? messageStore = null,
    RunDrainTracker? drain = null,
    ChatInputOptions? chatInput = null,
    IGuardrailEvaluator? guardrails = null) : ControllerBase
{
    private const int MaxForkedMessages = 10_000;

    /// <summary>Starts a new run from a step of this one and returns its id and conversation.</summary>
    [HttpPost("{runId}/fork")]
    [EnableRateLimiting(LariRateLimitPolicyNames.RunsPolicy)]
    public async Task<IActionResult> Fork(Guid runId, [FromBody] ForkRunRequest request)
    {
        if (!LariAuthorization.Has(User, LariPermissions.RunsFork) || !LariAuthorization.Has(User, LariPermissions.RunsExecute))
        {
            return Forbid();
        }

        if (drain is { IsDraining: true }) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "server_stopping" });

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId)!;
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var aborted = HttpContext.RequestAborted;
        var original = await runStore.GetAsync(new AgentRunId(runId), tenantId, aborted);
        // The copy carries the owner's private context (recalled memories, tool results), so only the owner forks.
        if (original is null || string.IsNullOrWhiteSpace(userId) || !string.Equals(original.UserId, userId, StringComparison.Ordinal))
        {
            return NotFound();
        }

        if (original.State is not (AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut or AgentRunState.Capped)
            || original.ParentRunId is not null || !Guid.TryParse(original.SessionId, out var sessionId) || messageStore is null)
        {
            return Conflict(new { code = "run_not_forkable", message = "Only a finished run of a conversation can be repeated." });
        }

        var agent = await agentRegistry.GetAsync(original.AgentId, tenantId, cancellationToken: aborted);
        if (agent is null || !agent.IsEnabled || !AgentAccessPolicy.CanRun(User, agent)
            || !AgentChannels.Serves(agent,
                User.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken) ? AgentChannels.Api : AgentChannels.Web)
            || !string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { code = "run_not_forkable", message = "The agent of this run is not available." });
        }

        var session = await sessionStore.GetAsync(sessionId, tenantId, aborted);
        if (session is null)
        {
            return StatusCode(StatusCodes.Status410Gone, new { code = "run_history_gone", message = "The conversation of this run was deleted." });
        }

        var newSessionId = Guid.CreateVersion7();
        var newRunId = Guid.CreateVersion7();
        var input = request.Message?.Trim() ?? string.Empty;
        // The correction is new user input: the same size limit and input guardrail as a new run, before anything is written.
        var maxCharacters = (chatInput ?? new ChatInputOptions()).MaxInputCharacters;
        if (input.Length > maxCharacters)
        {
            return ChatRequestSizeFilter.TooLarge(input.Length, maxCharacters, "The message");
        }

        if (input.Length > 0 && guardrails is not null)
        {
            var decision = await guardrails.EvaluateAsync(
                new GuardrailRequest(GuardrailStage.Input, input, tenantId)
                {
                    AgentId = agent.Id.Value.ToString(),
                    UserId = userId,
                    RunId = newRunId,
                    Channel = User.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken) ? AgentChannels.Api : AgentChannels.Web,
                },
                aborted);
            if (decision.Withholds)
            {
                return BadRequest(new
                {
                    code = "guardrail_blocked",
                    message = "The message was refused by a guardrail.",
                    reasons = decision.ReasonCodes.ToArray()
                });
            }

            input = decision.Content;
        }

        var history = await messageStore.GetHistoryAsync(sessionId, tenantId, MaxForkedMessages, aborted);
        var events = await eventStore.GetByRunAsync(tenantId, original.Id, 0, aborted);
        var plan = RunForkPlan.Create(history, events, original.Id, request.FromSequence, newSessionId, newRunId);
        if (plan.Refusal == RunForkRefusal.InsideRound)
        {
            return BadRequest(new { code = "fork_inside_round", message = "Choose a step after all the tool calls of its round finished." });
        }

        if (plan.Refusal == RunForkRefusal.HistoryGone)
        {
            return StatusCode(StatusCodes.Status410Gone, new { code = "run_history_gone", message = "What this run did up to that step is no longer kept." });
        }

        await sessionStore.UpsertAsync(session with
        {
            Id = newSessionId,
            CreatedAt = DateTimeOffset.UtcNow,
            UserId = userId,
            PinnedAt = null,
            ArchivedAt = null,
            AnswerFeedback = new()
        }, aborted);
        foreach (var message in plan.Messages)
        {
            await messageStore.AddAsync(message, aborted);
        }

        var run = new AgentRun(new AgentRunId(newRunId), agent.Id, agent.VersionId, AgentRunState.Created, input, tenantId, DateTimeOffset.UtcNow)
        {
            AgentName = RunLabels.ClipAgentName(agent.Name),
            InputPreview = RunLabels.InputPreviewOf(input.Length > 0 ? input : original.InputPreview ?? string.Empty),
            SessionId = newSessionId.ToString(),
            UserId = userId,
            PermissionCeiling = PermissionCeilings.FromPrincipal(User),
            ResolvedChatClientName = agent.ChatClientName,
            ResolvedModelId = agent.ModelId,
            ExecutionMode = AgentRunExecutionMode.Model,
            AllowsUserQuestions = original.AllowsUserQuestions,
            RequireApprovalForChanges = true,
            InputOrigin = original.InputOrigin,
            Channel = User.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken) ? AgentChannels.Api : AgentChannels.Web
        };
        await runStore.CreateAsync(run, aborted);
        _ = Task.Run(() => BackgroundRunDispatch.RunAsync(orchestrator, runStore, runEventBus, logger, run.Id, tenantId, drain));

        return Ok(new { RunId = newRunId, SessionId = newSessionId, ForkedFromRunId = runId, plan.ToolsRunAfter });
    }
}

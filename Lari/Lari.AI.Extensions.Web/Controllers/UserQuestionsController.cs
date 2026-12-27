using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The user's response to a question a run asked with <c>ask_user_question</c> (the run waits in <c>WaitingForInput</c>). Only the user
/// who owns the run may answer or dismiss it: a run of another user, another tenant or without an owner answers 404, also to a holder of
/// <c>lari.runs.manage_all</c>, who may cancel a run but never answers for someone. The response is recorded once (a second one gets
/// 409) and the run is resumed in the background. Answer texts are not logged.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/runs/{runId}/questions/{toolCallId}")]
public class UserQuestionsController : ControllerBase
{
    private readonly IAgentRuntime _runtime;
    private readonly IAgentRunOrchestrator _orchestrator;
    private readonly IRunStore _runStore;
    private readonly IRunEventBus _runEventBus;
    private readonly ILogger<UserQuestionsController> _logger;
    private readonly RunDrainTracker? _drain;

    /// <summary>Creates the controller.</summary>
    /// <param name="runtime">Records the response on the run's checkpoint.</param>
    /// <param name="orchestrator">Resumes the run after the response.</param>
    /// <param name="runStore">Loads the run for the ownership check.</param>
    /// <param name="runEventBus">Live event bus the background resume publishes to.</param>
    /// <param name="logger">Logger used by the background resume.</param>
    /// <param name="drain">Optional tracker that makes a stopping host wait for the resumed run.</param>
    public UserQuestionsController(
        IAgentRuntime runtime,
        IAgentRunOrchestrator orchestrator,
        IRunStore runStore,
        IRunEventBus runEventBus,
        ILogger<UserQuestionsController> logger,
        RunDrainTracker? drain = null)
    {
        _drain = drain;
        _runtime = runtime;
        _orchestrator = orchestrator;
        _runStore = runStore;
        _runEventBus = runEventBus;
        _logger = logger;
    }

    /// <summary>
    /// <c>POST api/lari/runs/{runId}/questions/{toolCallId}/answer</c>. Answers every question of the call and resumes the run.
    /// <paramref name="runId"/> may be the root run of a delegated specialist that asked. Returns 200 with a <c>message</c>; 400 with a
    /// <c>message</c> and an <c>errors</c> list when the answers do not fit the questions; 404 when the run is not the caller's; 409 when
    /// that call is not awaiting an answer (already responded, expired or cancelled).
    /// </summary>
    /// <param name="runId">The run that waits.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <param name="request">One answer per question, in the order they were asked.</param>
    [HttpPost("answer")]
    public Task<IActionResult> Answer(Guid runId, string toolCallId, [FromBody] UserQuestionAnswerRequest request)
    {
        var answers = request.ToAnswers();
        return RespondAsync(
            runId,
            toolCallId,
            target => _runtime.AnswerUserQuestionAsync(target, CurrentTenantId(), toolCallId, answers, HttpContext.RequestAborted),
            "Answer recorded; run continuation started.");
    }

    /// <summary>
    /// <c>POST api/lari/runs/{runId}/questions/{toolCallId}/dismiss</c>. Skips the question, so the agent goes on without an answer; no
    /// body. The status codes are those of the answer route.
    /// </summary>
    /// <param name="runId">The run that waits.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    [HttpPost("dismiss")]
    public Task<IActionResult> Dismiss(Guid runId, string toolCallId)
        => RespondAsync(
            runId,
            toolCallId,
            target => _runtime.DismissUserQuestionAsync(target, CurrentTenantId(), toolCallId, HttpContext.RequestAborted),
            "Question dismissed; run continuation started.");

    private async Task<IActionResult> RespondAsync(Guid runId, string toolCallId, Func<AgentRunId, Task> respond, string accepted)
    {
        var tenantId = CurrentTenantId();
        var run = await _runStore.GetAsync(new AgentRunId(runId), tenantId, HttpContext.RequestAborted);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (run is null || string.IsNullOrWhiteSpace(run.UserId) || !string.Equals(run.UserId, userId, StringComparison.Ordinal))
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return BadRequest(new { message = "A tool call id is required." });
        }

        // The question of a delegated specialist waits on the child run; answering by the root run reaches it.
        var target = await DelegatedApproval.ResolveAsync(_runStore, run.Id, tenantId, toolCallId, HttpContext.RequestAborted);
        if (!await DecisionCeiling.TryApplyAsync(_runStore, target, tenantId, PermissionCeilings.FromPrincipal(User), HttpContext.RequestAborted))
        {
            return Conflict(new { message = DecisionCeiling.Refused });
        }

        try
        {
            await respond(target);
        }
        catch (UserQuestionAnswerException exception)
        {
            return BadRequest(new { message = exception.Message, errors = exception.Errors });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }

        _ = Task.Run(() => BackgroundRunDispatch.RunAsync(_orchestrator, _runStore, _runEventBus, _logger, target, tenantId, _drain));
        return Ok(new { message = accepted });
    }

    private string CurrentTenantId() => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
}

/// <summary>Body of the answer route of a user question.</summary>
/// <param name="Answers">One answer per question, in the order they were asked.</param>
public sealed record UserQuestionAnswerRequest(List<UserQuestionAnswerInput>? Answers)
{
    /// <summary>The answers in the runtime's shape; a missing list or entry is empty, and the runtime refuses it.</summary>
    public IReadOnlyList<UserQuestionAnswer> ToAnswers() => UserQuestionAnswerInput.ToAnswers(Answers);
}

/// <summary>The answer to one question.</summary>
/// <param name="Selected">Labels of the chosen options.</param>
/// <param name="Other">A free text answer.</param>
public sealed record UserQuestionAnswerInput(List<string>? Selected, string? Other)
{
    internal static IReadOnlyList<UserQuestionAnswer> ToAnswers(IReadOnlyList<UserQuestionAnswerInput?>? answers)
        => [.. (answers ?? []).Select(answer => new UserQuestionAnswer(answer?.Selected ?? [], answer?.Other))];
}

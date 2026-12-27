using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class EvalSweepsControllerTests
{
    private const string Permission = "tests.evals";

    private sealed class Host : IEvalSweepHost
    {
        string IEvalSweepHost.Permission => EvalSweepsControllerTests.Permission;

        public Task<EvalSweepSetup> PrepareAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
            => Task.FromResult(new EvalSweepSetup([new EvalCase("C1", "case", [new EvalStep("hi")], _ => Task.CompletedTask)], new Variants(), new Judge()));
    }

    private sealed class Variants : IEvalVariantProvider
    {
        public Task<IEvalVariant> CreateAsync(EvalMatrixCell cell, CancellationToken cancellationToken)
            => throw new InvalidOperationException("no model in this test");
    }

    private sealed class Judge : IEvalJudge
    {
        public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken)
            => Task.FromResult<EvalVerdict?>(null);
    }

    private static EvalSweepsController Controller(string? permission, bool withHost = true)
    {
        var store = new InMemoryEvalStore();
        var claims = new List<Claim> { new(LariClaimTypes.TenantId, "t1"), new(ClaimTypes.NameIdentifier, "u1") };
        if (permission is not null) claims.Add(new Claim(LariClaimTypes.Permission, permission));
        return new EvalSweepsController(withHost ? new Host() : null, new EvalJobService(TimeProvider.System, store), store)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    private static EvalSweepRequest Request(string? resume = null) => new([new EvalMatrixCell("model-a")], ResumeRunId: resume);

    [Fact]
    public async Task WithoutAHost_TheRoutesAreAbsent()
        => Assert.IsType<NotFoundResult>(await Controller(Permission, withHost: false).Start(Request(), TestContext.Current.CancellationToken));

    [Fact]
    public async Task WithoutThePermission_ItIsForbidden()
        => Assert.IsType<ForbidResult>(await Controller(null).Start(Request(), TestContext.Current.CancellationToken));

    [Fact]
    public async Task ASweepWithoutCells_IsRefused()
        => Assert.IsType<BadRequestObjectResult>(await Controller(Permission).Start(new EvalSweepRequest([]), TestContext.Current.CancellationToken));

    [Fact]
    public async Task ResumingAnUnknownSweep_IsNotFound()
        => Assert.IsType<NotFoundObjectResult>(await Controller(Permission).Start(Request("missing"), TestContext.Current.CancellationToken));

    [Fact]
    public async Task ASweep_IsAccepted()
        => Assert.IsType<AcceptedResult>(await Controller(Permission).Start(Request(), TestContext.Current.CancellationToken));
}

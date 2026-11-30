using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>A decision reason (deny, cancel, inline reject) is limited to 500 characters and the limit answers 400.</summary>
public sealed class CoreApiDecisionReasonLimitTests
{
    private static readonly string TooLong = new('x', 501);
    private static readonly string Padded = string.Concat(new string(' ', 600), "ok");

    [Fact]
    public async Task DenyCancelAndInlineRejectRefuseAReasonOver500Characters()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var runId = Guid.NewGuid();

        using var deny = await tenant.Client.PostAsJsonAsync(
            "/api/lari/approvals/background/bga_unknown/deny", new { reason = TooLong }, cancellationToken);
        using var denyPadded = await tenant.Client.PostAsJsonAsync(
            "/api/lari/approvals/background/bga_unknown/deny", new { reason = Padded }, cancellationToken);
        using var cancel = await tenant.Client.PostAsJsonAsync(
            "/api/lari/approvals/background/bga_unknown/cancel", new { reason = TooLong }, cancellationToken);
        using var reject = await tenant.Client.PostAsync(
            $"/api/lari/runs/{runId}/approvals/call-1/reject?reason={TooLong}", null, cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, deny.StatusCode);
        Assert.Contains("500", await deny.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(HttpStatusCode.BadRequest, denyPadded.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, cancel.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, reject.StatusCode);

        // A reason within the limit reaches the lookup (the unknown action answers 404).
        using var within = await tenant.Client.PostAsJsonAsync(
            "/api/lari/approvals/background/bga_unknown/deny", new { reason = new string('x', 500) }, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, within.StatusCode);
    }
}

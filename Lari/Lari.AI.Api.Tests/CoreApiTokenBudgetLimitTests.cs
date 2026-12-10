using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// A token budget that sets a per-conversation or per-embedding limit may leave the total limit at 0 (no aggregate cap);
/// every other budget still needs a limit above zero.
/// </summary>
public sealed class CoreApiTokenBudgetLimitTests
{
    private const string BudgetsUrl = "/api/admin/budgets";

    private static object Budget(
        string limitType,
        decimal limit,
        int? perConversation = null,
        int? perEmbedding = null,
        int? total = null)
        => new
        {
            userId = (string?)null,
            limitType,
            limit,
            period = "Monthly",
            alertThreshold = 0.8m,
            isActive = true,
            currency = "USD",
            maxTokensPerConversation = perConversation,
            maxTokensPerEmbedding = perEmbedding,
            maxTokensTotal = total
        };

    private static async Task<string?> MessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.GetProperty("message").GetString();
    }

    [Theory]
    [InlineData(100, null)]
    [InlineData(null, 50)]
    [InlineData(100, 50)]
    public async Task ATokenBudgetWithAPerRequestLimit_AcceptsAZeroTotalLimit(int? perConversation, int? perEmbedding)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var created = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 0m, perConversation, perEmbedding), cancellationToken);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(0m, body.RootElement.GetProperty("limit").GetDecimal());
        Assert.True(body.RootElement.GetProperty("isUnlimited").GetBoolean());
    }

    [Fact]
    public async Task AZeroTotalLimit_MeansNoAggregateCap_ButThePerConversationLimitIsStillEnforced()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var created = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 0m, perConversation: 100), cancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var scope = factory.Services.CreateScope();
        var budgets = scope.ServiceProvider.GetRequiredService<IBudgetService>();

        // No aggregate cap: access is not refused although the stored limit is 0.
        await budgets.ValidateAccessAsync(tenant.TenantId, cancellationToken: cancellationToken);
        await budgets.ValidateConversationUsageAsync(tenant.TenantId, null, null, 100, cancellationToken);
        var exceeded = await Assert.ThrowsAsync<LariException>(async () =>
            await budgets.ValidateConversationUsageAsync(tenant.TenantId, null, null, 101, cancellationToken));
        Assert.Equal(LariErrorCategory.BudgetExceeded, exceeded.Category);
    }

    [Fact]
    public async Task ATotalLimitStillCapsTheBudget_AndIsNotMarkedUnlimited()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var withTotal = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 0m, perConversation: 100, total: 5000), cancellationToken);
        using var withLimit = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 1000m, perConversation: 100), cancellationToken);

        Assert.Equal(HttpStatusCode.Created, withTotal.StatusCode);
        Assert.Equal(HttpStatusCode.Created, withLimit.StatusCode);
        foreach (var response in new[] { withTotal, withLimit })
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            Assert.False(body.RootElement.GetProperty("isUnlimited").GetBoolean());
        }
    }

    [Fact]
    public async Task ZeroIsStillRefusedWithoutAPerRequestLimit_AndForCurrencyBudgets()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var currency = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Currency", 0m, perConversation: 100), cancellationToken);
        using var totalOnly = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 0m, total: 100), cancellationToken);
        using var noLimits = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 10m), cancellationToken);
        using var zeroNoLimits = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 0m), cancellationToken);
        using var negative = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", -1m, perConversation: 100), cancellationToken);

        foreach (var response in new[] { currency, totalOnly, noLimits, zeroNoLimits, negative })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Equal("The budget limit must be greater than zero.", await MessageAsync(currency, cancellationToken));
        Assert.Equal("The budget limit must be greater than zero.", await MessageAsync(totalOnly, cancellationToken));
        Assert.Equal("The budget limit must be greater than zero.", await MessageAsync(negative, cancellationToken));
        Assert.Contains("at least one limit", await MessageAsync(noLimits, cancellationToken));
        Assert.Equal("The budget limit must be greater than zero.", await MessageAsync(zeroNoLimits, cancellationToken));
    }

    [Fact]
    public async Task UpdatingABudget_FollowsTheSameRule()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var created = await tenant.Client.PostAsJsonAsync(
            BudgetsUrl, Budget("Tokens", 500m, perConversation: 100), cancellationToken);
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync(cancellationToken));
        var id = createdBody.RootElement.GetProperty("id").GetGuid();

        using var toZero = await tenant.Client.PutAsJsonAsync(
            $"{BudgetsUrl}/{id}", Budget("Tokens", 0m, perConversation: 100), cancellationToken);
        using var toZeroWithoutLimit = await tenant.Client.PutAsJsonAsync(
            $"{BudgetsUrl}/{id}", Budget("Tokens", 0m, total: 10), cancellationToken);

        Assert.Equal(HttpStatusCode.OK, toZero.StatusCode);
        using var body = JsonDocument.Parse(await toZero.Content.ReadAsStringAsync(cancellationToken));
        Assert.True(body.RootElement.GetProperty("isUnlimited").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, toZeroWithoutLimit.StatusCode);
    }
}

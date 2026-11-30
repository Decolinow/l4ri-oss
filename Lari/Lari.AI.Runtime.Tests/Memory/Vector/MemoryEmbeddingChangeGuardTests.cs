using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Vector;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

public sealed class MemoryEmbeddingChangeGuardTests
{
    private const string Tenant = VectorTierHarness.Tenant;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemoryEmbeddingChangeGuard Guard(VectorTierHarness harness)
        => new(harness.Policies, harness.States, harness.Resolver);

    private static MemoryEmbeddingProfile Recorded(string? module = null, string? model = null, int dimensions = 4)
        => new(module, model, dimensions, 0);

    private static ValueTask WriteEntryAsync(InMemoryMemoryAuditStore audit, params MemoryTierKind[] tiers)
        => audit.RecordAsync(
            new MemoryAuditEntry(Guid.NewGuid(), Tenant, "user-1", MemoryAuditAction.Write, "excerpt", DateTimeOffset.UtcNow)
            {
                MemoryId = "memory-1",
                Tiers = tiers
            },
            Ct);

    [Fact]
    public async Task AHostUpgradedWithVectorsAndNoRecordedProfile_RecordsTheProfileInForce_SoALaterChangeIsRefused()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        var audit = new InMemoryMemoryAuditStore();
        await WriteEntryAsync(audit, MemoryTierKind.FullText, MemoryTierKind.Vector);
        var guard = new MemoryEmbeddingChangeGuard(harness.Policies, harness.States, harness.Resolver, audit);

        // No state exists (the vectors were written before the embedding state did), the admin changes the embedding before any write.
        var check = await guard.CheckAsync(Tenant, new MemoryEmbeddingPolicy(Dimensions: 8), Ct);

        Assert.False(check.Allowed);
        Assert.Equal(MemoryEmbeddingChangeRefusedException.Code, check.Code);
        var recorded = (await harness.States.GetAsync(Tenant, Ct))!.Active!;
        Assert.Equal((null, null, 4, 0), (recorded.Module, recorded.Model, recorded.Dimensions, recorded.Generation));
    }

    [Fact]
    public async Task ATenantWhoseMemoriesNeverReachedTheVectorTier_MayStillChangeFreely()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        var audit = new InMemoryMemoryAuditStore();
        await WriteEntryAsync(audit, MemoryTierKind.FullText);
        var guard = new MemoryEmbeddingChangeGuard(harness.Policies, harness.States, harness.Resolver, audit);

        var check = await guard.CheckAsync(Tenant, new MemoryEmbeddingPolicy(Dimensions: 8), Ct);

        Assert.True(check.Allowed);
        Assert.Null(await harness.States.GetAsync(Tenant, Ct));
    }

    [Fact]
    public async Task APolicyEqualToTheStoredOne_AlwaysPasses_EvenWhenTheHostDefaultMoved()
    {
        var harness = new VectorTierHarness(hostDimensions: 8);
        await harness.SetStateAsync(Recorded(dimensions: 4));

        // The tenant never chose an embedding and the host now says 8, but this save does not change the embedding.
        var check = await Guard(harness).CheckAsync(Tenant, null, Ct);

        Assert.True(check.Allowed);
    }

    [Fact]
    public async Task ADifferentEmbedding_ForATenantWithoutVectors_Passes()
    {
        var harness = new VectorTierHarness();

        var check = await Guard(harness).CheckAsync(Tenant, new MemoryEmbeddingPolicy("openai", "text-embedding-3-small", 1536), Ct);

        Assert.True(check.Allowed);
        Assert.Null(check.Current);
        Assert.Equal(1536, check.Requested!.Dimensions);
    }

    [Fact]
    public async Task ADifferentPolicyThatResolvesToTheRecordedProfile_Passes()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetStateAsync(Recorded(model: "m1", dimensions: 4));

        var check = await Guard(harness).CheckAsync(Tenant, new MemoryEmbeddingPolicy(Model: "M1", Dimensions: 4), Ct);

        Assert.True(check.Allowed);
    }

    [Theory]
    [InlineData("openai", null, null)]
    [InlineData(null, "other-model", null)]
    [InlineData(null, null, 8)]
    public async Task AnEmbeddingThatDiffersFromTheRecordedOne_IsRefused_NamingBothProfilesAndTheEndpoint(string? module, string? model, int? dimensions)
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetStateAsync(Recorded());

        var check = await Guard(harness).CheckAsync(Tenant, new MemoryEmbeddingPolicy(module, model, dimensions), Ct);

        Assert.False(check.Allowed);
        Assert.Equal(MemoryEmbeddingChangeRefusedException.Code, check.Code);
        Assert.Contains("host default / module default model / 4 dimensions", check.Message);
        Assert.Contains(check.Requested!.Describe(), check.Message);
        Assert.Contains("POST /api/admin/memory/embedding/reindex", check.Message);
        Assert.NotNull(check.Current);
    }

    [Theory]
    [InlineData(MemoryReindexMode.Reindex)]
    [InlineData(MemoryReindexMode.Backfill)]
    public async Task AChange_WhileARunIsActive_IsRefusedWithItsOwnCode(MemoryReindexMode mode)
    {
        var harness = new VectorTierHarness();
        var now = harness.Clock.GetUtcNow();
        await harness.SetStateAsync(
            Recorded(), new MemoryReindexRun("run-1", mode, Recorded(dimensions: 8) with { Generation = 1 }, MemoryReindexState.Running, now, now, "admin"));

        var check = await Guard(harness).CheckAsync(Tenant, new MemoryEmbeddingPolicy(Dimensions: 16), Ct);

        Assert.False(check.Allowed);
        Assert.Equal(MemoryEmbeddingChangeCheck.ReindexInProgressCode, check.Code);
    }

    [Fact]
    public async Task ASpellingOfTheSameChoice_IsNotAChange()
    {
        var harness = new VectorTierHarness();
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy("OpenAI", "Model-A", 4));
        await harness.SetStateAsync(Recorded("openai", "model-a", 4));

        var check = await Guard(harness).CheckAsync(Tenant, new MemoryEmbeddingPolicy(" openai ", "model-a", 4), Ct);

        Assert.True(check.Allowed);
    }

    // ---- DescribeAsync -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Describe_WithoutRecordedProfile_ShowsThePolicyOrTheHostAsEffective()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);

        var host = await Guard(harness).DescribeAsync(Tenant, Ct);
        Assert.Equal("host", host.Source);
        Assert.Equal(4, host.Effective.Dimensions);
        Assert.Null(host.Pending);
        Assert.False(host.HasVectorData);

        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy(Dimensions: 16));
        var policy = await Guard(harness).DescribeAsync(Tenant, Ct);
        Assert.Equal("policy", policy.Source);
        Assert.Equal(16, policy.Effective.Dimensions);
        Assert.Null(policy.Pending);
    }

    [Fact]
    public async Task Describe_WithARecordedProfile_ShowsItAsEffective_AndThePolicyAsPendingWhenItDiffers()
    {
        var harness = new VectorTierHarness(hostDimensions: 4);
        await harness.SetStateAsync(Recorded());
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy(Model: "bigger", Dimensions: 4));

        var view = await Guard(harness).DescribeAsync(Tenant, Ct);

        Assert.Equal("active", view.Source);
        Assert.True(view.HasVectorData);
        Assert.Null(view.Effective.Model);
        Assert.Equal("bigger", view.Pending!.Model);
        Assert.False(view.HostDefaultChanged);
    }

    [Fact]
    public async Task Describe_FlagsAHostDefaultThatMovedUnderTheRecordedProfile()
    {
        var harness = new VectorTierHarness(hostDimensions: 8);
        await harness.SetStateAsync(Recorded(dimensions: 4));

        var view = await Guard(harness).DescribeAsync(Tenant, Ct);

        Assert.True(view.HostDefaultChanged);
        Assert.NotNull(view.Pending);
        Assert.Equal(8, view.HostDefault.Dimensions);
    }

    [Fact]
    public async Task Describe_DoesNotBlameTheHost_WhenThePolicyOwnsTheField()
    {
        var harness = new VectorTierHarness(hostDimensions: 8);
        await harness.SetStateAsync(Recorded(dimensions: 4));
        await harness.SetPolicyAsync(new MemoryEmbeddingPolicy(Dimensions: 4));

        var view = await Guard(harness).DescribeAsync(Tenant, Ct);

        Assert.False(view.HostDefaultChanged);
        Assert.Null(view.Pending);
    }
}

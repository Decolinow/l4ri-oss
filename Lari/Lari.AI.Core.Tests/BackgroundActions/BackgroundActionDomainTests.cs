using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.BackgroundActions;

public class BackgroundActionDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static BackgroundAction Make(BackgroundActionStatus status = BackgroundActionStatus.PendingApproval)
        => new(
            BackgroundActionId.New(), "t", "u", Guid.NewGuid(), Guid.NewGuid(), "call", "tool", ToolRisk.Write,
            status, Now, Now.AddDays(7), "key")
        {
            ProtectedArguments = "cipher",
            ArgumentsIv = "iv",
            RequiresApproval = true
        };

    // --- state machine ---

    public static IEnumerable<object[]> AllPairs()
    {
        foreach (var from in Enum.GetValues<BackgroundActionStatus>())
        {
            foreach (var to in Enum.GetValues<BackgroundActionStatus>())
            {
                yield return [from, to];
            }
        }
    }

    private static readonly HashSet<(BackgroundActionStatus, BackgroundActionStatus)> Legal =
    [
        (BackgroundActionStatus.PendingApproval, BackgroundActionStatus.Approved),
        (BackgroundActionStatus.PendingApproval, BackgroundActionStatus.Rejected),
        (BackgroundActionStatus.PendingApproval, BackgroundActionStatus.Cancelled),
        (BackgroundActionStatus.PendingApproval, BackgroundActionStatus.Expired),
        (BackgroundActionStatus.Approved, BackgroundActionStatus.Running),
        (BackgroundActionStatus.Approved, BackgroundActionStatus.Cancelled),
        (BackgroundActionStatus.Approved, BackgroundActionStatus.Failed),
        (BackgroundActionStatus.Running, BackgroundActionStatus.Succeeded),
        (BackgroundActionStatus.Running, BackgroundActionStatus.Failed),
        (BackgroundActionStatus.Running, BackgroundActionStatus.Approved),
        (BackgroundActionStatus.Running, BackgroundActionStatus.Cancelled)
    ];

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void EveryTransitionIsLegalExactlyWhenTheStateDiagramSaysSo(BackgroundActionStatus from, BackgroundActionStatus to)
        => Assert.Equal(Legal.Contains((from, to)), BackgroundActionTransitions.CanTransition(from, to));

    [Fact]
    public void TerminalStatesHaveNoWayOut()
    {
        foreach (var terminal in Enum.GetValues<BackgroundActionStatus>().Where(BackgroundActionTransitions.IsTerminal))
        {
            Assert.DoesNotContain(Enum.GetValues<BackgroundActionStatus>(), to => BackgroundActionTransitions.CanTransition(terminal, to));
        }

        Assert.Equal(
            [BackgroundActionStatus.Succeeded, BackgroundActionStatus.Failed, BackgroundActionStatus.Rejected, BackgroundActionStatus.Expired, BackgroundActionStatus.Cancelled],
            Enum.GetValues<BackgroundActionStatus>().Where(BackgroundActionTransitions.IsTerminal).ToArray());
    }

    [Fact]
    public void IllegalMoves_ThrowAndLeaveTheOriginalUntouched()
    {
        var running = Make(BackgroundActionStatus.Running);
        var pending = Make();
        var done = Make(BackgroundActionStatus.Succeeded);

        Assert.Throws<InvalidBackgroundActionTransitionException>(() => running.Approve("x", null, Now));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => running.Reject("x", "r", Now, Retention));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => pending.RequestCancellation("x", null, Now));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => pending.Claim("n", TimeSpan.FromMinutes(1), Now));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => pending.Succeed("r", false, null, Now, Retention));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => pending.Fail("e", null, Now, Retention));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => pending.Requeue("e", null, Now));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => done.Approve("x", null, Now));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => done.Cancel("x", null, Now, Retention));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => done.Fail("e", null, Now, Retention));
        Assert.Throws<InvalidBackgroundActionTransitionException>(() => pending.RenewLease(Now));
        Assert.Equal(BackgroundActionStatus.Running, running.Status);
        Assert.Equal(BackgroundActionStatus.PendingApproval, pending.Status);
    }

    [Fact]
    public void TheExceptionNamesTheActionAndBothStates()
    {
        var action = Make();
        var error = Assert.Throws<InvalidBackgroundActionTransitionException>(() => action.Claim("n", TimeSpan.FromMinutes(1), Now));

        Assert.Equal(BackgroundActionStatus.PendingApproval, error.From);
        Assert.Equal(BackgroundActionStatus.Running, error.To);
        Assert.Contains(action.Id, error.Message);
    }

    [Fact]
    public void Approve_RecordsTheDecisionAndKeepsTheArgumentsForTheExecutor()
    {
        var approved = Make().Approve("bob", "fine", Now);

        Assert.Equal(BackgroundActionStatus.Approved, approved.Status);
        Assert.Equal("bob", approved.DecidedBy);
        Assert.Equal(Now, approved.DecidedAt);
        Assert.Equal("fine", approved.DecisionReason);
        Assert.Equal("cipher", approved.ProtectedArguments);
        Assert.Null(approved.FinishedAt);
        Assert.Null(approved.RetainUntil);
    }

    [Fact]
    public void Claim_TakesALeaseCountsTheAttemptAndRaisesTheFencingToken()
    {
        var approved = Make().Approve("bob", null, Now);

        var first = approved.Claim("node-1", TimeSpan.FromMinutes(2), Now);
        var retried = first.Requeue("busy", "busy", Now).Claim("node-2", TimeSpan.FromMinutes(2), Now.AddMinutes(1));

        Assert.Equal(BackgroundActionStatus.Running, first.Status);
        Assert.Equal("node-1", first.LeaseOwner);
        Assert.Equal(Now.AddMinutes(2), first.LeaseExpiresAt);
        Assert.Equal(1, first.Attempts);
        Assert.Equal(1, first.FencingToken);
        Assert.Equal(Now, first.StartedAt);
        Assert.Equal(2, retried.Attempts);
        Assert.Equal(2, retried.FencingToken);
        Assert.Equal(Now, retried.StartedAt);
        Assert.Equal("node-2", retried.LeaseOwner);
    }

    [Fact]
    public void RenewLease_PushesTheLeaseOutOfARunningActionOnly()
    {
        var running = Make().Approve("b", null, Now).Claim("n", TimeSpan.FromMinutes(1), Now);

        var renewed = running.RenewLease(Now.AddMinutes(5));

        Assert.Equal(Now.AddMinutes(5), renewed.LeaseExpiresAt);
        Assert.Equal(running.FencingToken, renewed.FencingToken);
        Assert.Equal(running.Attempts, renewed.Attempts);
    }

    [Fact]
    public void EveryEndingDropsTheArgumentsAndTheLease_AndSetsWhenTheActionIsDeleted()
    {
        var running = Make().Approve("b", null, Now).Claim("n", TimeSpan.FromMinutes(1), Now);
        var endings = new[]
        {
            running.Succeed("ok", false, null, Now, Retention),
            running.Fail("e", "c", Now, Retention),
            Make().Reject("b", "r", Now, Retention),
            Make().Cancel("b", null, Now, Retention),
            Make().Expire(Now, Retention),
            Make().Approve("b", null, Now).Cancel("b", null, Now, Retention)
        };

        foreach (var ended in endings)
        {
            Assert.True(ended.IsTerminal);
            Assert.Null(ended.ProtectedArguments);
            Assert.Null(ended.ArgumentsIv);
            Assert.Null(ended.LeaseOwner);
            Assert.Null(ended.LeaseExpiresAt);
            Assert.Equal(Now, ended.FinishedAt);
            Assert.Equal(Now + Retention, ended.RetainUntil);
        }
    }

    [Fact]
    public void Requeue_KeepsTheArgumentsAndSetsTheRetryTime()
    {
        var running = Make().Approve("b", null, Now).Claim("n", TimeSpan.FromMinutes(1), Now);

        var requeued = running.Requeue("busy", "busy", Now.AddSeconds(30));

        Assert.Equal(BackgroundActionStatus.Approved, requeued.Status);
        Assert.Equal("cipher", requeued.ProtectedArguments);
        Assert.Equal(Now.AddSeconds(30), requeued.NextAttemptAt);
        Assert.Equal("busy", requeued.Error);
        Assert.Null(requeued.LeaseOwner);
        Assert.False(requeued.IsTerminal);
    }

    [Fact]
    public void Succeed_ClearsAnEarlierRetryError()
    {
        var running = Make().Approve("b", null, Now).Claim("n", TimeSpan.FromMinutes(1), Now).Requeue("busy", "busy", Now).Claim("n", TimeSpan.FromMinutes(1), Now);

        var ok = running.Succeed("done", true, "tool-output/x.txt", Now, Retention);

        Assert.Null(ok.Error);
        Assert.Null(ok.ErrorCode);
        Assert.Equal("done", ok.Result);
        Assert.True(ok.ResultTruncated);
        Assert.Equal("tool-output/x.txt", ok.ResultReference);
    }

    // --- ids ---

    [Fact]
    public void Ids_HaveThePrefixAnd128BitsOfRandomnessAndAreNeverRepeated()
    {
        var ids = Enumerable.Range(0, 2000).Select(_ => BackgroundActionId.New()).ToArray();

        Assert.All(ids, id =>
        {
            Assert.StartsWith("bga_", id);
            Assert.Equal(26, id.Length);
            Assert.True(BackgroundActionId.IsWellFormed(id));
        });
        Assert.Equal(ids.Length, ids.Distinct().Count());
        // Not sequential: consecutive ids share no long prefix beyond the marker.
        Assert.DoesNotContain(ids.Zip(ids.Skip(1)), pair => pair.First[4..10] == pair.Second[4..10]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bga_")]
    [InlineData("bga_short")]
    [InlineData("xyz_AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("bga_AAAAAAAAAAAAAAAAAAAAA!")]
    [InlineData("bga_AAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("BGA_AAAAAAAAAAAAAAAAAAAAAA")]
    public void MalformedIds_AreNotWellFormed(string? value) => Assert.False(BackgroundActionId.IsWellFormed(value));

    // --- cursor ---

    [Fact]
    public void ACursor_RoundTripsAndOrdersNewestFirst()
    {
        var older = Make() with { Id = "bga_AAAAAAAAAAAAAAAAAAAAAA", RequestedAt = Now };
        var newer = Make() with { Id = "bga_BBBBBBBBBBBBBBBBBBBBBB", RequestedAt = Now.AddMinutes(1) };
        var sameTimeLowerId = Make() with { Id = "bga_AAAAAAAAAAAAAAAAAAAAAA", RequestedAt = Now.AddMinutes(1) };

        var cursor = BackgroundActionCursor.Encode(newer);

        Assert.True(BackgroundActionCursor.TryDecode(cursor, out var at, out var id));
        Assert.Equal(newer.RequestedAt, at);
        Assert.Equal(newer.Id, id);
        Assert.True(BackgroundActionCursor.IsAfter(older, at, id));
        Assert.True(BackgroundActionCursor.IsAfter(sameTimeLowerId, at, id));
        Assert.False(BackgroundActionCursor.IsAfter(newer, at, id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("!!!")]
    [InlineData("bm90LWEtY3Vyc29y")]
    public void AGarbageCursorIsRejected(string? cursor) => Assert.False(BackgroundActionCursor.TryDecode(cursor, out _, out _));

    // --- queries ---

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(25, 25)]
    [InlineData(100000, 200)]
    public void TheQueryLimitIsClamped(int limit, int expected)
        => Assert.Equal(expected, new BackgroundActionQuery("t") { Limit = limit }.EffectiveLimit);

    // --- the tool descriptor ---

    [Fact]
    public void ADescriptorRunsInlineByDefault()
    {
        var descriptor = new ToolDescriptor("t", "d", []);

        Assert.Equal(ToolExecutionMode.Inline, descriptor.ExecutionMode);
        Assert.False(descriptor.IsIdempotent);
    }

    [Theory]
    [InlineData(ToolRisk.ReadOnly, false, true)]
    [InlineData(ToolRisk.Write, false, false)]
    [InlineData(ToolRisk.Write, true, true)]
    [InlineData(ToolRisk.Destructive, false, false)]
    [InlineData(ToolRisk.Privileged, true, true)]
    public void ARetrySafeToolIsAReadOnlyOneOrOneDeclaredIdempotent(ToolRisk risk, bool idempotent, bool expected)
        => Assert.Equal(expected, new ToolDescriptor("t", "d", []) { Risk = risk, IsIdempotent = idempotent }.IsRetrySafe);

    // --- masking ---

    [Fact]
    public void SummarizeArguments_MasksSensitiveFieldsCutsLongValuesAndBoundsTheWhole()
    {
        var json = "{\"to\":\"a@b.c\",\"apiKey\":\"sk-live-123456789\",\"Authorization\":\"Bearer abcdefghijkl\",\"body\":\"" + new string('z', 500) + "\"}";

        var summary = SensitiveText.SummarizeArguments(json)!;

        Assert.Contains("to=a@b.c", summary);
        Assert.Contains("apiKey=***", summary);
        Assert.Contains("Authorization=***", summary);
        Assert.DoesNotContain("sk-live", summary);
        Assert.DoesNotContain("abcdefghijkl", summary);
        Assert.True(summary.Length <= SensitiveText.DefaultMaxSummaryLength + 1);
        Assert.Contains("…", summary);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("{}", "(no arguments)")]
    [InlineData("[1,2]", "(arguments not shown)")]
    [InlineData("not json", "(arguments not shown)")]
    public void SummarizeArguments_HandlesEmptyAndNonObjectInput(string? json, string? expected)
        => Assert.Equal(expected, SensitiveText.SummarizeArguments(json));

    [Fact]
    public void SummarizeArguments_ShowsNestedValuesAsPlaceholders()
        => Assert.Equal("obj={…}, list=[3 items], n=5, flag=true", SensitiveText.SummarizeArguments("{\"obj\":{\"a\":1},\"list\":[1,2,3],\"n\":5,\"flag\":true}"));

    [Theory]
    [InlineData("{\"password\":\"hunter2\",\"x\":1}", "hunter2")]
    [InlineData("login with password=hunter2 now", "hunter2")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstu", "abcdefghijklmnopqrstu")]
    [InlineData("key sk-abcdefghijklmnop used", "sk-abcdefghijklmnop")]
    [InlineData("jwt eyJhbGciOiJI.eyJzdWIiOiIx.SflKxwRJSMeKKF2QT4 ok", "eyJhbGciOiJI")]
    [InlineData("{\"client_secret\": \"s3cr3t-value\"}", "s3cr3t-value")]
    public void RedactSecrets_RemovesCredentialsFromFreeText(string text, string secret)
    {
        var redacted = SensitiveText.RedactSecrets(text);

        Assert.DoesNotContain(secret, redacted);
        Assert.Contains(SensitiveText.Mask, redacted);
    }

    [Fact]
    public void RedactSecrets_LeavesOrdinaryTextAlone()
        => Assert.Equal("The message was sent to a@b.c at 10:00.", SensitiveText.RedactSecrets("The message was sent to a@b.c at 10:00."));

    [Fact]
    public void RedactAndCap_CutsAfterRedactingAndSaysSo()
    {
        var (text, truncated) = SensitiveText.RedactAndCap("token=abc123 " + new string('a', 100), 20);
        var (small, notTruncated) = SensitiveText.RedactAndCap("short", 20);

        Assert.True(truncated);
        Assert.Equal(20, text.Length);
        Assert.DoesNotContain("abc123", text);
        Assert.False(notTruncated);
        Assert.Equal("short", small);
    }
}

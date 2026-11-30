using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Tools.Domain;

public class ToolInvocationResultTests
{
    [Fact]
    public void StructuredMembers_DefaultToNothing()
    {
        var result = new ToolInvocationResult("id", "text");

        Assert.Null(result.ErrorCode);
        Assert.False(result.IsRetryable);
        Assert.Null(result.StructuredContentJson);
    }

    [Fact]
    public void PositionalConstruction_EqualsTheSameCallWithDefaultMembers()
    {
        var plain = new ToolInvocationResult("id", "text", true);
        var withDefaults = new ToolInvocationResult("id", "text", true)
        {
            ErrorCode = null,
            IsRetryable = false,
            StructuredContentJson = null
        };

        Assert.Equal(plain, withDefaults);
    }

    [Fact]
    public void StructuredMembers_ParticipateInEquality()
    {
        var plain = new ToolInvocationResult("id", "text", true);

        Assert.NotEqual(plain, plain with { ErrorCode = ToolErrorCodes.Timeout, IsRetryable = true });
    }

    [Fact]
    public void ErrorCodes_AreStableStrings()
    {
        Assert.Equal("tool_not_visible", ToolErrorCodes.NotVisible);
        Assert.Equal("invalid_arguments", ToolErrorCodes.InvalidArguments);
        Assert.Equal("authorization_denied", ToolErrorCodes.Denied);
        Assert.Equal("approval_required", ToolErrorCodes.ApprovalRequired);
        Assert.Equal("approval_rejected", ToolErrorCodes.ApprovalRejected);
        Assert.Equal("rate_limited", ToolErrorCodes.Limited);
        Assert.Equal("timeout", ToolErrorCodes.Timeout);
        Assert.Equal("tool_error", ToolErrorCodes.ToolError);
        Assert.Equal("tool_failed", ToolErrorCodes.ToolFailed);
    }
}

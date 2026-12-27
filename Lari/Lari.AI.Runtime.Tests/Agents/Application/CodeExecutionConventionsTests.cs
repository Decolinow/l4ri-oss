using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class CodeExecutionConventionsTests
{
    [Fact]
    public void OnlyAReadOnlyToolThatNeedsNoApprovalIsCallableFromCode()
    {
        var read = new ToolDescriptor("list_invoices", "Lists invoices.", []) { AllowCodeCalls = true };

        Assert.True(CodeExecutionConventions.MayBeCalledFromCode(read));
        Assert.False(CodeExecutionConventions.MayBeCalledFromCode(read with { AllowCodeCalls = false }));
        Assert.False(CodeExecutionConventions.MayBeCalledFromCode(read with { RequiresApproval = true }));
        Assert.False(CodeExecutionConventions.MayBeCalledFromCode(read with { Risk = ToolRisk.Write }));
        Assert.False(CodeExecutionConventions.MayBeCalledFromCode(read with { Risk = ToolRisk.Destructive }));
        Assert.False(CodeExecutionConventions.MayBeCalledFromCode(read with { IsPaid = true }));
        Assert.False(CodeExecutionConventions.MayBeCalledFromCode(read with { ExecutionMode = ToolExecutionMode.Background }));
    }
}

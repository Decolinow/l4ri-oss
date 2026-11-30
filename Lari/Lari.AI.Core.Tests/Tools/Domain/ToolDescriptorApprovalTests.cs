using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Tools.Domain;

public class ToolDescriptorApprovalTests
{
    [Fact]
    public void EffectiveRequiresApproval_ReadOnlyWithoutFlag_IsFalse()
    {
        var tool = new ToolDescriptor("read_tool", "Reads", []);

        Assert.False(tool.EffectiveRequiresApproval);
    }

    [Fact]
    public void EffectiveRequiresApproval_WriteWithoutFlag_IsFalse()
    {
        var tool = new ToolDescriptor("write_tool", "Writes", []) { Risk = ToolRisk.Write };

        Assert.False(tool.EffectiveRequiresApproval);
    }

    [Fact]
    public void EffectiveRequiresApproval_PrivilegedWithoutExplicitFlag_IsTrue()
    {
        var tool = new ToolDescriptor("card_block", "Blocks a card", []) { Risk = ToolRisk.Privileged };

        Assert.False(tool.RequiresApproval);
        Assert.True(tool.EffectiveRequiresApproval);
    }

    [Fact]
    public void EffectiveRequiresApproval_DestructiveWithoutExplicitFlag_IsTrue()
    {
        var tool = new ToolDescriptor("delete_record", "Deletes", []) { Risk = ToolRisk.Destructive };

        Assert.True(tool.EffectiveRequiresApproval);
    }

    [Fact]
    public void EffectiveRequiresApproval_ExplicitFlagOnReadOnly_IsTrue()
    {
        var tool = new ToolDescriptor("search", "Searches", []) { RequiresApproval = true };

        Assert.True(tool.EffectiveRequiresApproval);
    }
}

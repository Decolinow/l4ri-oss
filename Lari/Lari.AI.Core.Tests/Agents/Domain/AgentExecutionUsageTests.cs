using Lari.AI.Core.Agents.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Agents.Domain;

public class AgentExecutionUsageTests
{
    [Fact]
    public void StagedAttachmentsAreEmptyByDefault() =>
        Assert.Empty(new AgentExecutionUsage().StagedAttachments);

    [Fact]
    public void StagedAttachmentsCanBeSetAndReadBack()
    {
        var usage = new AgentExecutionUsage();
        var file = new AttemptFile("f1", "notes.txt", "attachments/01-notes.txt", 12, new string('A', 64));

        usage.SetStagedAttachments([file]);

        Assert.Equal([file], usage.StagedAttachments);
    }

    [Fact]
    public void TheStoredListCannotBeChangedThroughTheReturnedOne()
    {
        var usage = new AgentExecutionUsage();
        var source = new List<AttemptFile> { new("f1", "a.txt", "attachments/01-a.txt", 1, "H") };
        usage.SetStagedAttachments(source);

        source.Clear();
        ((AttemptFile[])usage.StagedAttachments)[0] = new AttemptFile("other", "b.txt", "attachments/01-b.txt", 2, "X");

        Assert.Equal("f1", Assert.Single(usage.StagedAttachments).FileId);
    }
}

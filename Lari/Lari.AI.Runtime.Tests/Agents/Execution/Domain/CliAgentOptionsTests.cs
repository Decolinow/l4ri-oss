using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliAgentOptionsTests
{
    private static readonly string Absolute = Path.Combine(Path.GetTempPath(), "lari-cli-options");

    [Fact]
    public void SessionsRoot_MustBeAbsolute()
    {
        var options = new CliAgentOptions { Enabled = true, SessionsRoot = "relative/sessions" };

        var failure = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("Runtime:CliAgents:SessionsRoot", failure.Message, StringComparison.Ordinal);
        Assert.Contains("absolute", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionsRoot_AnAbsolutePathIsAccepted()
        => new CliAgentOptions { Enabled = true, SessionsRoot = Absolute }.Validate();

    [Fact]
    public void SessionsRoot_IsReadFromConfiguration()
    {
        var values = new Dictionary<string, string?> { ["Runtime:CliAgents:SessionsRoot"] = Absolute, ["Runtime:CliAgents:WorkspaceRoot"] = Absolute + "-work" };

        var options = CliAgentOptions.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

        Assert.Equal(Absolute, options.SessionsRoot);
        Assert.Equal(Absolute + "-work", options.WorkspaceRoot);
    }
}

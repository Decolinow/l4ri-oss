using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Extensions.Web.Protocols;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class AgentProtocolExposureTests
{
    private static AgentProtocolOptions Options(params (string Key, string Value)[] settings)
        => AgentProtocolOptions.From(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(item => item.Key, item => (string?)item.Value))
            .Build());

    [Fact]
    public void BothProtocolsAreOffAndNoWebOriginIsAllowedByDefault()
    {
        var options = Options();

        Assert.False(options.McpEnabled);
        Assert.False(options.A2AEnabled);
        Assert.True(options.AllowsOrigin(string.Empty));
        Assert.Equal(TimeSpan.FromSeconds(AgentProtocolOptions.DefaultStreamSeconds), options.StreamLimit);
        Assert.False(options.AllowsOrigin("http://localhost:3000"));
    }

    [Fact]
    public void NoAgentIsExposedUntilListed()
    {
        var id = Guid.NewGuid();

        Assert.False(Options().Exposes(id, "Sales"));
        Assert.True(Options(("Lari:AgentProtocols:Agents:0", "sales")).Exposes(id, "Sales"));
        Assert.True(Options(("Lari:AgentProtocols:Agents:0", id.ToString())).Exposes(id, "Sales"));
        Assert.False(Options(("Lari:AgentProtocols:Agents:0", "Support")).Exposes(id, "Sales"));
        Assert.True(Options(("Lari:AgentProtocols:Agents:0", "*")).Exposes(id, "Sales"));
    }

    [Fact]
    public void OnlyAListedOriginIsAllowed()
    {
        var options = Options(("Lari:AgentProtocols:AllowedOrigins:0", "https://inspector.example/"));

        Assert.True(options.AllowsOrigin("https://inspector.example"));
        Assert.False(options.AllowsOrigin("https://inspector.example.attacker.example"));
    }

    [Fact]
    public void ToolNamesUseTheMcpCharactersAndStayUniqueWhenAgentNamesCollide()
    {
        var first = Agent("Sales helper");
        var second = Agent("Sales_helper");
        var third = Agent("Atenção");

        var named = McpServerController.Named([first, second, third]);

        Assert.Equal($"agent_Sales_helper_{first.Id.Value:N}", named[0].Name);
        Assert.Equal($"agent_Sales_helper_{second.Id.Value:N}", named[1].Name);
        Assert.Equal("agent_Aten__o", named[2].Name);
    }

    private static AgentDefinition Agent(string name) => AgentDefinitions.CreateDefault(name, name, name);
}

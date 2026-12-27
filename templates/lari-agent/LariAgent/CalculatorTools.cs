using Lari.AI.Core.Tools.Ports;

namespace LariAgent;

/// <summary>The tools of the agent. Each public method with a tool name is one tool.</summary>
public sealed class CalculatorTools
{
    /// <summary>Adds two numbers.</summary>
    [System.ComponentModel.Description("Adds two numbers.")]
    [ToolName("add")]
    public int Add(int left, int right) => left + right;
}

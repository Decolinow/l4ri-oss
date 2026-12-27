using System.ComponentModel;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Tools.BuiltIn;

/// <summary>
/// Lists <c>ask_user_question</c> in the tool registry, so it can be put on an agent. The agent runtime handles a call itself (it
/// pauses the run); this method only answers a caller that cannot wait for the user, such as a deterministic plan or a hook.
/// </summary>
public sealed class UserQuestionTools
{
    /// <summary>The <c>ask_user_question</c> tool.</summary>
    [LariTool(
        UserQuestionTool.Name, Annotation = "Asking you a question",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description(UserQuestionTool.Description)]
    public string AskUserQuestion(
        [Description("1 to 4 questions, each with a header, a question and 2 to 4 options.")] JsonElement questions)
        => "Nobody can be asked in this run. Continue with a sensible default, or stop and say what you need.";
}

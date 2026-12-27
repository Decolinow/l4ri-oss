using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Keeps a question from offering the user something the agent cannot or may not do. The runtime asks every registered guard before
/// it pauses a run on <c>ask_user_question</c>; a refused question is not shown, and the reason goes back to the model.
/// </summary>
public interface IUserQuestionGuard
{
    /// <summary>Null to let the questions be asked, or the reason, written for the model, that they are not.</summary>
    string? Refuse(IReadOnlyList<UserQuestion> questions);
}

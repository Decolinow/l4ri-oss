using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Tests.Tools;

/// <summary>
/// Reads the text a built-in tool gives the model. A tool reports an expected failure by throwing
/// <see cref="ToolExecutionException"/>; the reflection invoker turns that into the error result whose response is the
/// exception message, so a test that checks the model-facing text reads it here.
/// </summary>
internal static class ToolText
{
    public static async Task<string> Text(this Task<string> call)
    {
        try
        {
            return await call;
        }
        catch (ToolExecutionException failure)
        {
            return failure.Message;
        }
    }

    public static string Run(Func<string> call)
    {
        try
        {
            return call();
        }
        catch (ToolExecutionException failure)
        {
            return failure.Message;
        }
    }
}

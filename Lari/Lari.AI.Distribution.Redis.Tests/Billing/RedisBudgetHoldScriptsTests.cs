using System.Reflection;
using System.Text.RegularExpressions;
using Lari.AI.Distribution.Redis.Billing;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Billing;

/// <summary>
/// The hold scripts are built from a shared helper block and a body. Redis only compiles them at the first call, and the contract
/// tests that run them need a real Redis, so a mistake in how the pieces are joined stayed unseen until a host used the layer.
/// These checks need no Redis.
/// </summary>
public sealed class RedisBudgetHoldScriptsTests
{
    private static IEnumerable<(string Name, string Script)> Scripts()
        => typeof(RedisBudgetHoldScripts)
            .GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string) && field.Name.EndsWith("Script", StringComparison.Ordinal))
            .Select(field => (field.Name, (string)field.GetRawConstantValue()!));

    [Fact]
    public void Every_script_is_found()
        => Assert.True(Scripts().Count() >= 5, "the reflection found fewer scripts than the class declares");

    [Fact]
    public void The_helper_block_and_the_body_are_separated_by_a_line_break()
    {
        // "end" followed at once by a word fuses into one identifier ("endlocal") and Redis answers "'=' expected near ...".
        foreach (var (name, script) in Scripts())
        {
            Assert.DoesNotMatch(new Regex(@"\bend[A-Za-z_]"), script);
            Assert.DoesNotMatch(new Regex(@"\)(local|return|redis|for|if|while)\b"), script);
            Assert.True(script.Length > 0, name);
        }
    }
}

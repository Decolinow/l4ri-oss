using System.Text.RegularExpressions;

namespace Lari.AI.Core.Shared;

/// <summary>
/// The one rule for what counts as test data, by name only: a whole word "QA", "TESTE", "EVAL" or "livetest", the words
/// "test only", a title that starts with "eval ", a harness or local generator run, a command-line probe, or an identifier that starts "qa_" or "teste-"; also the names the
/// test tooling leaves behind ("lari-smoke-", "Eval UI", a disposable account, a "nao-existe" model id, a numbered tester and a
/// spreadsheet formula probe). The word "test"
/// alone is not a mark: real content says it. The console applies the same words (<c>isTestName</c> in @lari/web).
/// </summary>
public static partial class TestNames
{
    /// <summary>True when any of the names matches the rule. Empty names never match.</summary>
    public static bool IsTest(params string?[] names) => names.Any(name => !string.IsNullOrEmpty(name) && Pattern().IsMatch(name.Trim()));

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:QA|TESTE|EVAL|LIVETEST|[Ll]ivetest|[Tt]est[- ]only)(?![\p{L}\p{N}])|^eval\s|^[Hh]arness(?![\p{L}\p{N}])|^[Cc]omfy[Uu][Ii] local still(?![\p{L}\p{N}])|(?<![\p{L}\p{N}])(?:CLI|parent) probe(?![\p{L}\p{N}])|^(?:qa|teste)[-_]|^[Ll]ari-smoke(?![\p{L}\p{N}])|^Eval UI(?![\p{L}\p{N}])|^[Dd]isposable[-_ ](?:user|account|admin|member|viewer|tester)(?![\p{L}])|^disposable-[a-z0-9-]*\d|(?<![\p{L}\p{N}])nao-existe(?![\p{L}\p{N}])|^[A-Z]{2}\d{1,3} Tester$|=HYPERLINK\(|^Teste (?!A/B)(?=[A-Z0-9])|^PV\d{1,3}(?![\p{L}\p{N}])|^(?:cli-sec|lari-demo-tmp)(?![\p{L}\p{N}])", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Pattern();
}

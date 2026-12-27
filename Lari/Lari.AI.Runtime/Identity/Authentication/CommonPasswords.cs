namespace Lari.AI.Runtime.Identity.Authentication;

/// <summary>
/// The built-in list of passwords too common to accept. Besides the listed values, it refuses one or two repeated characters, runs
/// of the alphabet, the digits or a keyboard row, and a common word dressed up with digits, symbols or look-alike characters
/// (<c>P@ssw0rd123!</c>). No external service is asked.
/// </summary>
internal static class CommonPasswords
{
    private static readonly HashSet<string> Listed = Words("""
        1234567890 0123456789 12345678910 123456789a a123456789 1234512345 1122334455 1234554321 123123123123 123456123456
        1q2w3e4r5t 1q2w3e4r5t6y q1w2e3r4t5 1qaz2wsx3edc qazwsxedcr qwertyuiop qwerty12345 qwerty123456 asdfghjkl1 zxcvbnm123
        123qweasdzxc 147258369a 159753159753 987654321a 9876543210 abcd123456 abc1234567 123456abcd aa12345678
        """);

    private static readonly HashSet<string> Bases = Words("""
        password passwords passw passwd pass senha senhas minhasenha mypassword novasenha senhanova mudar mudarsenha trocar trocarsenha
        admin administrator administrador adm root superuser user usuario login master secret segredo changeme default teste test
        testing temp temporary welcome bemvindo letmein qwerty qwertyuiop asdfgh asdfghjkl zxcvbnm abc abcd abcdef iloveyou teamo
        amor jesus deus princess sunshine dragon monkey football futebol baseball basketball superman batman starwars pokemon
        flamengo corinthians palmeiras saopaulo santos vasco gremio cruzeiro atletico brasil brazil liverpool chelsea barcelona
        manchester chocolate michael jennifer daniel gabriel lucas rafael mariana juliana summer winter spring autumn whatever
        trustno freedom shadow computer internet google lari
        """);

    private static readonly string[] Runs =
    [
        "0123456789012345678901234567890123456789",
        "abcdefghijklmnopqrstuvwxyz",
        "qwertyuiopasdfghjklzxcvbnm",
        "1qaz2wsx3edc4rfv5tgb6yhn7ujm"
    ];

    /// <summary>Whether <paramref name="password"/> is too common to accept.</summary>
    public static bool Contains(string password)
    {
        var lower = password.Trim().ToLowerInvariant();
        if (lower.Length == 0 || Listed.Contains(lower) || lower.Distinct().Count() <= 2 || IsRun(lower))
        {
            return true;
        }

        // What is left once the digits and symbols around the word are dropped, with look-alikes read as letters.
        var core = lower.Trim(lower.Where(character => !char.IsLetter(character)).Distinct().ToArray());
        var word = new string(core
            .Select(character => character switch
            {
                '@' or '4' => 'a',
                '0' => 'o',
                '1' or '!' => 'i',
                '3' => 'e',
                '$' or '5' => 's',
                '7' => 't',
                _ => character
            })
            .Where(char.IsLetter)
            .ToArray());
        return word.Length > 0 && Bases.Contains(word);
    }

    private static bool IsRun(string value)
        => Runs.Any(run => run.Contains(value, StringComparison.Ordinal) || Reverse(run).Contains(value, StringComparison.Ordinal));

    private static string Reverse(string value) => new(value.Reverse().ToArray());

    private static HashSet<string> Words(string text)
        => new(text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
}

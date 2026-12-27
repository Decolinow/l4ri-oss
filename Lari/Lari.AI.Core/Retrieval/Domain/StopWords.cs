namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The function words of English, Portuguese and Spanish, with greetings and acknowledgements. They are written without accents:
/// compare a term after folding its accents and case.
/// </summary>
public static class StopWords
{
    private static readonly HashSet<string> Words = new(StringComparer.Ordinal)
    {
        // English
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "can", "do", "does", "for", "from", "has", "have", "how", "i", "if", "in",
        "is", "it", "its", "me", "my", "of", "on", "or", "our", "so", "that", "the", "their", "them", "then", "there", "they", "this",
        "to", "was", "we", "were", "what", "when", "where", "which", "who", "why", "will", "with", "you", "your",
        // Portuguese
        "ao", "aos", "as", "com", "como", "da", "das", "de", "dele", "dela", "do", "dos", "e", "ela", "ele", "em", "entre", "era",
        "essa", "esse", "esta", "este", "eu", "foi", "ha", "isso", "isto", "ja", "mais", "mas", "meu", "minha", "na", "nas", "nao", "no",
        "nos", "o", "os", "ou", "para", "pela", "pelo", "por", "qual", "quando", "que", "se", "sem", "seu", "sua", "sao", "tem", "um",
        "uma", "uns", "umas", "voce",
        // Greetings and acknowledgements
        "ok", "okay", "yes", "yeah", "thanks", "thank", "hi", "hello", "hey", "bye", "please", "sim", "obrigado", "obrigada", "valeu",
        "oi", "ola", "tchau", "gracias", "hola", "vale",
        // Spanish
        "el", "la", "los", "las", "un", "una", "unos", "unas", "del", "al", "y", "o", "en", "con", "por", "para", "es", "son", "fue",
        "que", "como", "mi", "tu", "su", "lo", "le", "les", "pero", "sin", "sobre", "este", "esta", "ese", "esa"
    };

    /// <summary>Whether the lower-case term without accents is a function word.</summary>
    public static bool Contains(string foldedTerm) => Words.Contains(foldedTerm);
}

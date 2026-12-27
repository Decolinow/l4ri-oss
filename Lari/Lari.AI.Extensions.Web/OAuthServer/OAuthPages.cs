using System.Text;
using System.Text.Encodings.Web;

namespace Lari.AI.Extensions.Web.OAuthServer;

// The only public screens: plain server-rendered forms, no script, nothing from the console. Every value is HTML encoded.
internal static class OAuthPages
{
    public static string SignIn(bool portuguese, string transaction, string? error)
        => Page(portuguese, portuguese ? "Vincular conta" : "Link account",
            Error(error)
            + Form(transaction,
                Field(portuguese ? "E-mail ou usuário" : "Email or username", "identifier", "text", "username")
                + Field(portuguese ? "Senha" : "Password", "password", "password", "current-password")
                + Button("signin", portuguese ? "Entrar" : "Sign in")));

    public static string SecondFactor(bool portuguese, string transaction, string? error)
        => Page(portuguese, portuguese ? "Verificação em duas etapas" : "Two-step verification",
            Error(error)
            + Form(transaction,
                Field(portuguese ? "Código do aplicativo autenticador" : "Code from your authenticator app", "code", "text", "one-time-code")
                + Button("code", portuguese ? "Confirmar" : "Confirm")));

    public static string Consent(bool portuguese, string transaction)
    {
        string[] allowed = portuguese
            ? ["Conversar com os seus agentes por voz, em seu nome", "Consultar e controlar os dispositivos da casa liberados para você"]
            : ["Talk to your agents by voice, in your name", "Read and control the home devices you are allowed to use"];
        var list = new StringBuilder("<ul>");
        foreach (var item in allowed)
        {
            list.Append("<li>").Append(Encode(item)).Append("</li>");
        }

        list.Append("</ul>");
        return Page(portuguese, portuguese ? "Autorizar a Alexa" : "Authorize Alexa",
            "<p>" + Encode(portuguese ? "A skill da Alexa vai poder:" : "The Alexa skill will be able to:") + "</p>"
            + list
            // Another person can send a linking address of their own Alexa account: the approval would give them these rights.
            + "<p><strong>" + Encode(portuguese
                ? "Autorize só se você mesmo começou este vínculo agora, no seu aplicativo Alexa. Se recebeu este endereço de outra pessoa, cancele."
                : "Authorize only if you started this linking yourself just now, in your own Alexa app. If someone sent you this address, cancel.")
            + "</strong></p>"
            + Form(transaction,
                Button("approve", portuguese ? "Autorizar" : "Authorize") + Button("deny", portuguese ? "Cancelar" : "Cancel")));
    }

    public static string Message(bool portuguese, string message)
        => Page(portuguese, portuguese ? "Vincular conta" : "Link account", "<p role=\"alert\">" + Encode(message) + "</p>");

    private static string Form(string transaction, string content)
        => "<form method=\"post\" action=\"authorize\">"
            + "<input type=\"hidden\" name=\"transaction\" value=\"" + Encode(transaction) + "\">"
            + content + "</form>";

    private static string Field(string label, string name, string type, string autocomplete)
        => "<label>" + Encode(label) + "<input name=\"" + name + "\" type=\"" + type + "\" autocomplete=\"" + autocomplete
            + "\" maxlength=\"256\" required></label>";

    private static string Button(string action, string label)
        => "<button type=\"submit\" name=\"action\" value=\"" + action + "\">" + Encode(label) + "</button>";

    private static string Error(string? error) => error is null ? string.Empty : "<p role=\"alert\">" + Encode(error) + "</p>";

    private static string Encode(string value) => HtmlEncoder.Default.Encode(value);

    private static string Page(bool portuguese, string title, string body)
        => "<!doctype html><html lang=\"" + (portuguese ? "pt-BR" : "en") + "\"><head><meta charset=\"utf-8\">"
            + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>" + Encode(title) + "</title>"
            + "<style>body{font-family:system-ui,sans-serif;max-width:22rem;margin:3rem auto;padding:0 1rem}"
            + "label{display:block;margin:0 0 1rem}input{display:block;width:100%;box-sizing:border-box;padding:.6rem;font-size:1rem}"
            + "button{padding:.6rem 1rem;margin:0 .5rem .5rem 0;font-size:1rem}[role=alert]{color:#a40000}</style></head><body><h1>"
            + Encode(title) + "</h1>" + body + "</body></html>";
}

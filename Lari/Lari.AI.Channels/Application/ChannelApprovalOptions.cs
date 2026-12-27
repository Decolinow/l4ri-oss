namespace Lari.AI.Channels.Application;

/// <summary>Approving a tool call by replying on a channel. Off by default, per tenant and per tool.</summary>
public sealed class ChannelApprovalOptions
{
    /// <summary>The master switch. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>Tenants where it works; <c>*</c> means every tenant. Default none.</summary>
    public IList<string> Tenants { get; set; } = [];

    /// <summary>Tools that may be approved by a reply. A tool also needs a renderer and a class below high. Default none.</summary>
    public IList<string> Tools { get; set; } = [];

    /// <summary>The class of each tool. A tool that is not here is <see cref="ChannelApprovalRisk.High"/>: console only.</summary>
    public IDictionary<string, ChannelApprovalRisk> ToolRisks { get; set; } = new Dictionary<string, ChannelApprovalRisk>(StringComparer.Ordinal);

    /// <summary>Tools that are always high whatever <see cref="ToolRisks"/> says, such as publishing and payment tools.</summary>
    public IList<string> HighRiskTools { get; set; } = [];

    /// <summary>
    /// Address of the console. When set, a linked approver is sent a link for a call that cannot be decided by reply; when null the
    /// channel shows its own message.
    /// </summary>
    public string? ConsoleUrl { get; set; }

    /// <summary>The console page of a tool, when it is not the approvals page (for example a review screen).</summary>
    public IDictionary<string, string> ConsolePaths { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Text sent with the link; <c>{0}</c> is the address.</summary>
    public string ConsoleNoticeMessage { get; set; } = "Há um pedido que só pode ser aprovado no console: {0}";

    /// <summary>Minutes a reply is accepted; never longer than the tool approval timeout.</summary>
    public int ReplyWindowMinutes { get; set; } = 60;

    /// <summary>Replies, as a whole message, that approve.</summary>
    public IList<string> YesWords { get; set; } = ["sim", "s", "aprovo", "aprovar", "yes"];

    /// <summary>Replies, as a whole message, that reject.</summary>
    public IList<string> NoWords { get; set; } = ["não", "nao", "n", "rejeito", "no"];

    /// <summary>Unclear replies after which the prompt is closed and left to the console.</summary>
    public int MaxInvalidReplies { get; set; } = 3;

    /// <summary>A longer prompt is not sent: a channel could cut it, and what is approved must be shown whole.</summary>
    public int MaxPromptLength { get; set; } = 1000;

    /// <summary>Culture the renderers write in.</summary>
    public string Culture { get; set; } = "pt-BR";

    /// <summary>Last line of every prompt.</summary>
    public string Footer { get; set; } = "Responda sim ou não.";
    /// <summary>Title of the approve button.</summary>
    public string YesButton { get; set; } = "Sim";
    /// <summary>Title of the reject button.</summary>
    public string NoButton { get; set; } = "Não";
    /// <summary>Asks for the authenticator code of a medium-risk approval.</summary>
    public string AskCodeMessage { get; set; } = "Digite o código do seu autenticador. Você tem 2 minutos.";
    /// <summary>For a wrong or already used code.</summary>
    public string WrongCodeMessage { get; set; } = "Código errado ou já usado. Envie o código atual.";
    /// <summary>After too many wrong codes.</summary>
    public string TooManyCodesMessage { get; set; } = "Muitas tentativas; aprove no console.";
    /// <summary>For a code after its time.</summary>
    public string CodeExpiredMessage { get; set; } = "O prazo do código venceu. Aprove de novo para enviar outro código.";
    /// <summary>For a medium-risk approval by someone without an authenticator.</summary>
    public string NeedsAuthenticatorMessage { get; set; } = "Sem autenticador cadastrado, aprove no console.";
    /// <summary>After an approval.</summary>
    public string ApprovedMessage { get; set; } = "Gravado.";
    /// <summary>After a rejection, or when the decision was refused.</summary>
    public string NothingDoneMessage { get; set; } = "Nada foi gravado.";
    /// <summary>For an unclear reply.</summary>
    public string UnclearMessage { get; set; } = "Responda só sim ou não; a aprovação continua aberta.";
    /// <summary>For someone who may not decide.</summary>
    public string NotAllowedMessage { get; set; } = "Só quem pediu pode aprovar; use o console.";
    /// <summary>For a requester in a tenant that needs a second person.</summary>
    public string SecondPersonMessage { get; set; } = "Outra pessoa precisa aprovar. Responda não para recusar, ou use o console.";
    /// <summary>For an approval said in audio.</summary>
    public string VoiceMessage { get; set; } = "Aprovação por áudio não vale. Toque no botão ou digite SIM.";
    /// <summary>For a reply that quotes another message or comes before the prompt.</summary>
    public string NotThisRequestMessage { get; set; } = "Essa resposta não é deste pedido. Responda à última mensagem de aprovação.";
    /// <summary>When the prompt can no longer be decided by reply.</summary>
    public string UseConsoleMessage { get; set; } = "Este pedido não pode mais ser respondido aqui; aprove no console.";
    /// <summary>After the reply window.</summary>
    public string ExpiredMessage { get; set; } = "O prazo venceu; aprove no console.";
    /// <summary>After a console decision.</summary>
    public string DecidedElsewhereMessage { get; set; } = "Esse pedido já foi decidido no console.";
    /// <summary>When a newer prompt replaces an open one.</summary>
    public string SupersededMessage { get; set; } = "O pedido anterior continua no console.";
    /// <summary>When the decision failed and its effect is unknown.</summary>
    public string UnconfirmedMessage { get; set; } = "Não foi possível confirmar; confira no console.";

    /// <summary>Whether the feature is on for the tenant.</summary>
    public bool IsOnFor(string tenantId)
        => Enabled && Tenants.Any(entry => entry == "*" || string.Equals(entry, tenantId, StringComparison.OrdinalIgnoreCase));
}

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>The framework's own translations of the runtime messages, used when the host registers no localizer.</summary>
internal static class BuiltInRuntimeNotices
{
    /// <summary>The text in the language of the notice, or <see langword="null"/> to keep the English default.</summary>
    public static string? Localize(RuntimeNotice notice)
    {
        if (!string.Equals(notice.Language, "pt-BR", StringComparison.Ordinal))
        {
            return null;
        }

        string Argument(string name) => notice.Arguments.GetValueOrDefault(name) ?? string.Empty;
        const string Unfinished = " O pedido não foi concluído.";
        return notice.Code switch
        {
            RuntimeNoticeCodes.DelegatedApprovalRejected => Argument("reason") is { Length: > 0 } reason
                ? $"O pedido foi cancelado e nada foi executado. Texto escrito: «{reason.TrimEnd('.')}». Mensagem não aprova: a aprovação é só pelo botão do pedido. Para seguir, peça de novo."
                : "A ação foi recusada. Nada foi executado. Peça de novo dizendo o que deve mudar, ou faça você mesmo.",
            RuntimeNoticeCodes.CostLimit => $"Execução interrompida: o limite de custo (US$ {Argument("limit").Replace('.', ',')}) foi atingido.",
            RuntimeNoticeCodes.RootIterationLimit => $"Execução interrompida: o limite de iterações da execução inteira ({Argument("limit")}) foi atingido.",
            RuntimeNoticeCodes.IterationLimit => $"Execução interrompida: o limite de iterações ({Argument("limit")}) foi atingido.",
            RuntimeNoticeCodes.ToolCallLimit => $"Execução interrompida: o limite de chamadas de ferramentas ({Argument("limit")}) foi atingido.",
            RuntimeNoticeCodes.RootToolCallLimit => $"Execução interrompida: o limite de chamadas de ferramentas da execução inteira ({Argument("limit")}) foi atingido.",
            RuntimeNoticeCodes.RepeatedToolCall => $"Execução interrompida: a mesma chamada de ferramenta, com os mesmos argumentos, foi repetida {Argument("limit")} vezes seguidas.",
            RuntimeNoticeCodes.LimitUnfinishedAfterChanges =>
                $"{Argument("reason")}{Unfinished} Chamadas que alteraram dados antes da interrupção: {Argument("calls")}. Confira-as antes de pedir de novo, para nada ser criado duas vezes.",
            RuntimeNoticeCodes.LimitUnfinishedAfterReads =>
                $"{Argument("reason")}{Unfinished} Ferramentas concluídas antes da interrupção: {Argument("tools")}. Não há registro de outra alteração.",
            RuntimeNoticeCodes.LimitUnfinishedNothingDone =>
                $"{Argument("reason")}{Unfinished} Nenhuma ferramenta tinha terminado, então nada foi alterado.",
            _ => null,
        };
    }
}

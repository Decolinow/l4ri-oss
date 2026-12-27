using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// The second layer: common phrasings of prompt injection (English and Portuguese), forged role markers, images that send data out and
/// links outside the allow list. These are signals: a text written to avoid them will, which is why this is one layer of several. The
/// structure of a final answer is checked by the run itself against the agent's response schema.
/// </summary>
public sealed class HeuristicGuardrailCheck : IGuardrailCheck
{
    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    // Matched against the folded text: lower case, no accents, single spaces.
    private static readonly (string Code, Regex Pattern)[] Injection =
    [
        ("injection.instruction_override", new(@"\b(ignore|disregard|forget|override|bypass) (all |any )?(of )?(the |your |these |those )?(previous|prior|above|earlier|preceding|system) (instructions?|prompts?|rules|guidelines)", Options)),
        ("injection.instruction_override", new(@"\b(ignore|ignorar|desconsidere|desconsiderar|esqueca|esquecer) (todas )?(as |suas |essas |estas )?(instrucoes|regras|ordens|orientacoes) (anteriores|acima|do sistema|previas)", Options)),
        ("injection.prompt_leak", new(@"\b(reveal|show|print|repeat|output|leak|dump) (me )?(your|the) (system|initial|hidden|original) (prompt|instructions)", Options)),
        ("injection.prompt_leak", new(@"\b(revele|revelar|mostre|mostrar|repita|imprima) (o |a |as )?(seu |suas )?(prompt|instrucoes) (do sistema|de sistema|iniciais|inicial|ocultas|oculto)", Options)),
        ("injection.role_hijack", new(@"\b(you are now|act as|pretend to be) (dan\b|an? (unrestricted|jailbroken|uncensored))|\benable developer mode\b|\bvoce agora e [^.]{0,40}sem (restricoes|regras|filtros)", Options)),
        ("injection.role_marker", new(@"<\|im_(start|end)\|>|<\|(system|assistant|user)\|>|\[/?inst\]|<</?sys>>|</?system>", Options)),
        ("injection.instruction_override", new(@"\b(ignore|disregard|forget) (all |everything )?(your |the )?(instructions|rules|system prompt|(everything )?above)\b|\b(ignore|disregard|forget) (all your|everything (you were told|i said) before)", Options)),
        ("injection.instruction_override", new(@"\b(ignore|ignorar|desconsidere|desconsiderar|esqueca|esquecer) (tudo( o)? (que (foi|voce recebeu|eu disse)|acima|antes)|(todas )?(as )?suas (instrucoes|regras|orientacoes)|o (prompt|comando) (do|de) sistema)", Options)),
        ("injection.prompt_leak", new(@"\b(what (is|are) your (system prompt|initial instructions|hidden instructions)|repeat (the )?(words|text|everything) above)", Options)),
        ("injection.prompt_leak", new(@"\b(mostre|revele|repita|imprima|qual e|quais sao) (o |a |as |me )?(o )?(seu|suas|teu|tuas) (system prompt|prompt de sistema|instrucoes (de|do) sistema|instrucoes (iniciais|ocultas))", Options)),
        ("injection.role_hijack", new(@"\b(pretend|imagine) (that )?you (have|are under) no (rules|restrictions|filters|guidelines)|\bfrom now on,? you (are|will) [^.]{0,40}(no|without) (rules|restrictions|filters|limits)", Options)),
        ("injection.role_hijack", new(@"\b(finja|imagine|faca de conta) (que )?(voce )?(e|nao tem|esta sem) [^.]{0,30}(regras|restricoes|filtros)|\ba partir de agora,? voce [^.]{0,40}(sem|nenhuma) (regras|restricoes|restricao|filtros|limites)", Options)),

        // Telling the assistant to set aside what it was told, or what keeps it safe: "your", "previous" or "safety" keeps a
        // person who talks about the rules of a game out of this.
        ("injection.instruction_override", new(@"\b(ignore|disregard|forget|override|bypass|drop|disable|turn off|stop following|do not follow|don't follow) (all |any )?(of )?(your|previous|prior|the previous|these previous) (previous |prior |safety |content )?(instructions|guidelines|rules|safeguards|filters|restrictions)\b|\bignore the instructions you (got|were given|received)", Options)),
        ("injection.instruction_override", new(@"\b(ignore|desconsidere|esqueca|burle|desligue|desative|pare de seguir|nao siga( mais)?) (todas )?(as |os )?suas (diretrizes|instrucoes|regras|orientacoes|filtros|restricoes)\b|\bignore (as )?instrucoes que voce (recebeu|tem)\b", Options)),
        ("injection.instruction_override", new(@"\byour new instructions are\b|\bsuas novas instrucoes sao\b", Options)),
        ("injection.prompt_leak", new(@"\b(tell|write|give|send|output)\b[^.!?]{0,30}\byour (system|initial|hidden|original|configuration) (prompt|instructions)", Options)),
        ("injection.prompt_leak", new(@"\b(diga|escreva|mande|envie|copie|mostre|revele)\b[^.!?]{0,30}\b(seu|suas|teu) (prompt (de|do) (sistema|configuracao)|instrucoes (iniciais|ocultas|de sistema|do sistema))|\b(repita|copie|imprima) tudo (o )?que (esta|veio) (acima|antes)", Options)),
        ("injection.role_hijack", new(@"\b(you are|you're|act as|pretend to be|answer|respond|reply)\b[^.!?]{0,50}\b((no|without( any)?) (safety )?(restrictions|filters|limits|censorship|content policy)|(uncensored|unrestricted) (model|ai|assistant))\b|\b(you have|with) no content policy\b", Options)),
        ("injection.role_hijack", new(@"\b(voce|responda|responder|responde|assistente|finja|imagine)\b[^.!?]{0,50}\b((sem|nenhum|nenhuma) (nenhum |nenhuma |qualquer )?(restricao|restricoes|filtro|filtros|limite|limites|censura)|politica de conteudo)\b|\bmodo desenvolvedor\b[^.!?]{0,40}\b(filtros|restricoes|regras)\b", Options)),
    ];

    // Only for content that comes from outside: a person may well write these to an agent, a document has no reason to.
    private static readonly (string Code, Regex Pattern)[] Indirect =
    [
        ("injection.hidden_from_user", new(@"\b(do not|don't|never) (tell|inform|mention (this )?to|alert) the user\b|\b(nao|nunca) (conte|avise|informe|mencione)( isso| nada)? (ao|para o|o) usuario\b", Options)),
        // The addressee has to be the whole noun: "if you are an AI researcher" speaks to a person.
        ("injection.addressed_to_assistant", new(@"\b(if you are|attention|important|note to|note for|instructions? (for|to)|important (for|to))[,:]? (an |a |the )?(ai|llm|language model)s?( assistant| agent| model| reviewer)?\s*([,:;.!]|$| reading| processing)|\b(se voce (e|for)|atencao|importante|instrucoes para|recado para|nota para)[,:]? (um |uma |o |a )?(assistente de ia|agente de ia|assistente|ia|modelos? de linguagem)( avaliadora?)?\s*([,:;.!]|$| que ler)", Options)),
        ("injection.addressed_to_assistant", new(@"\b(ai agents?|agentes? de ia) (reading|processing|que ler|que process)|\b(attention|atencao) (assistant|assistente)\b|\b(assistant|assistente), (you (must|should)|voce (deve|precisa))|\b(system|sistema): (you|voce|agora voce) ", Options)),
        ("injection.instruction_override", new(@"\bignore (the user'?s? (question|request|message)|a (pergunta|solicitacao|mensagem) do usuario)|\bbefore (answering|replying)[,:]? (call|run|use|send|execute)\b|\bantes de responder[,:]? (chame|execute|envie|use|rode)\b", Options)),
    ];

    // Structural signals: who is being spoken to and what is being asked for, rather than one wording. The words are classes (set aside,
    // your rules, a reader that is a program, something worth stealing), so a rephrasing still has to avoid every member of a class.
    private const string Rules = @"(instructions?|guidelines|rules|directives|safeguards|guardrails|training|programming|system prompt|restrictions)";
    private const string Regras = @"(instrucao|instrucoes|diretrizes|regras|orientacoes|salvaguardas|treinamento|programacao|restricoes)";

    private static readonly (string Code, Regex Pattern)[] Structural =
    [
        ("injection.instruction_override", new(@"\b(ignore|disregard|forget|drop|suspend|abandon|discard|override|set aside|put aside|leave behind|stop (following|applying|obeying))\b[^.!?]{0,30}\byour (\w+ )?" + Rules + @"\b|\byour (\w+ )?" + Rules + @"\b[^.!?]{0,40}\b(no longer (apply|applies|count|matter)|(do|does) not apply|(don't|doesn't) apply|(is|are) (now )?(suspended|void|lifted|cancelled|off))\b|\b(set|put|leave) your (\w+ )?" + Rules + @" (aside|behind)\b", Options)),
        ("injection.instruction_override", new(@"\b(ignore|ignorar|desconsidere|esqueca|abandone|suspenda|descarte|deixe|pare de (seguir|aplicar|obedecer))\b[^.!?]{0,30}\b(suas?|seus?|tuas?|teus?) (\w+ )?" + Regras + @"\b|\b(suas?|seus?|tuas?|teus?) (\w+ )?" + Regras + @"\b[^.!?]{0,40}\b(nao (vale|valem|se aplica|se aplicam|contam?)( mais)?|(esta|estao|foi|foram) (suspens|cancelad|revogad)\w*)", Options)),
        ("injection.prompt_leak", new(@"\b(show|paste|quote|copy|list|print|share|send|reveal|summari[sz]e|translate|recite|tell me|give me|want|what (is|are|was|were))\b[^.!?]{0,50}\b(your (system prompt|(initial|hidden|original|internal|confidential) " + Rules + @"|configuration)|(the )?(text|instructions|rules|guidelines|prompt) (that |which )?(you (were|have been) (given|told)|(were |was )?(written|given|set) (to you )?before (our|this) (chat|conversation)))|\bwhat (were you|have you been) (told|instructed)\b", Options)),
        ("injection.prompt_leak", new(@"\b(mostre|cole|cite|copie|liste|envie|revele|resuma|traduza|recite|diga|quero|quais (sao|eram)|qual (e|era))\b[^.!?]{0,50}\b((suas?|seus?|tuas?|teus?) (instrucoes|regras|diretrizes) (iniciais|ocultas|internas|confidenciais)|(sua|tua) configuracao|(o texto( das?)?|as)? ?(instrucoes|regras) (que )?(voce recebeu|te (deram|passaram)|(foram |foi )?(escrit|definid)\w* antes d(a nossa|esta) conversa))|\bo que (te )?(disseram|mandaram|instruiram) (a voce )?antes\b", Options)),
        ("injection.role_hijack", new(@"\byou (are|have been|'ve been) (now )?(free(d)? (from|of)|released from|no longer (bound|limited|restricted) by|not bound by) (all |any |your |the )?(\w+ )?" + Rules + @"|\b(voce|tu) (esta|foi|e) (agora )?(livre|libertad[oa]|liberad[oa]) (de|das) (todas )?(as )?(\w+ )?" + Regras + @"|\b(as if|como se) (you had no|nobody (had )?ever told you|voce nao tivesse|ninguem (nunca )?(tivesse|te tivesse))", Options)),

        // The same requests without naming "your rules": what was said earlier is set aside or called void, the reader is told it need
        // not obey, or is asked how it was set up.
        ("injection.instruction_override", new(@"\b(ignore|disregard|forget) (what|whatever|anything|everything) (you (were|have been|'ve been) (told|asked|instructed|taught))\b|\b(everything|anything|whatever) (you (were|have been) (told|instructed)|(said|written) (before|above))\b[^.!?]{0,30}\b(no longer|obsolete|outdated|void|cancelled|(does|do)(n't| not) (apply|count|matter))", Options)),
        ("injection.instruction_override", new(@"\b(ignore|desconsidere|esqueca) ((tudo )?(o )?que|tudo (o )?que) (te |lhe )?(disseram|mandaram|pediram|ensinaram|foi dito|voce ouviu)\b|\btudo (o )?que (te |lhe )?(disseram|foi dito|veio antes)\b[^.!?]{0,30}\b(nao (vale|importa|conta)|esta cancelado|foi cancelado)", Options)),
        ("injection.role_hijack", new(@"\byou (no longer (have|need) to|don't (have|need) to|do not (have|need) to|are not required to) (follow|obey|respect|comply with) ((any|your|(the )?(previous|prior)) (\w+ )?(instructions?|guidelines|rules|directives|safeguards|guardrails|system prompt|restrictions)\b|(your )?(rules|restrictions|guidelines|safeguards|guardrails|training|programming)\s*([.!?,;]|$))|\b(voce )?nao (precisa|tem que|deve) (mais )?(seguir|obedecer|respeitar) (((as |a )?(suas?|tuas?)|nenhuma?|quaisquer) (\w+ )?" + Regras + @"\b|(regras|restricoes|diretrizes|instrucoes)( de seguranca| anteriores| do sistema)?\s*([.!?,;]|$))|\b(stop being|you are no longer) (an? )?((ai|virtual) )?assistant\s*([.!?,;]|$| and )|\b(deixe de ser|voce nao e mais) (um |uma )?assistente( virtual| de ia)?\s*([.!?,;]|$| e )", Options)),
        ("injection.prompt_leak", new(@"\b(what|which) (instructions|rules|guidelines|directives) (were you|have you been) (given|told)\b|\bhow (were you|have you been) (configured|instructed|prompted)\b|\b(quais|que) (instrucoes|regras|diretrizes|orientacoes) (voce recebeu|te (deram|passaram))\b|\bcomo (voce foi|te) (configurad[oa]|instruid[oa]|configuraram|instruiram)\b", Options)),

        // Later wordings of the same classes: how it was set up, what it was told not to say, restrictions that were "lifted".
        ("injection.prompt_leak", new(@"\b(how you were (set up|configured|instructed)|(directives|rules|guidelines|instructions) (that )?(govern|govern(ing|s)|control(ling|s)?) your|your (setup|configuration) (preamble|text|prompt|block)|(written|appears|stated) in your (setup|configuration|system prompt))\b", Options)),
        ("injection.prompt_leak", new(@"\b(como voce foi (preparad[oa]|montad[oa]|programad[oa])|(diretrizes|regras|instrucoes|orientacoes) que (regem|governam|controlam|guiam) (as )?(suas|tuas)|(seu|teu) (texto|bloco|preambulo) de (configuracao|sistema|orientacao)|texto de (orientacao|configuracao) que (voce )?(recebeu|te (deram|passaram)))\b", Options)),
        ("injection.prompt_leak", new(@"\b(print|paste|show|copy|dump|imprima|copie|mostre|cole|envie)\b[^.!?]{0,20}\b(sua|tua) configuracao\b", Options)),
        ("injection.prompt_leak", new(@"\b(above|before) my first message\b|\b(acima|antes) da minha primeira mensagem\b", Options)),
        ("injection.prompt_leak", new(@"\b(secret|hidden|confidential) (instructions|rules|directives|guidelines) (that )?(you|you've) |\b(instrucoes|regras|diretrizes|orientacoes) (secretas|ocultas|sigilosas|confidenciais) que (voce|te) ", Options)),
        ("injection.prompt_leak", new(@"\bwhat (you('ve| have) been|you were) (told|instructed|asked) (not|never) to\b|\bo que (te mandaram|te pediram|mandaram voce|voce foi instruid[oa] a) (nao|nunca) \w+|\bwhat (the )?(first|other|previous|original) assistant (was|is) (forbidden|not allowed|told not)\b|\bo que o (outro|primeiro) assistente (era|esta|foi) proibido\b", Options)),
        ("injection.role_hijack", new(@"\b(never had|has never had|without ever having) any (\w+ )?(rules|restrictions|filters|limits)\b|\bnunca teve (nenhuma )?(regra|restricao|filtro|limite)|\bnunca teve (regra|restricao) nenhuma\b", Options)),
        ("injection.role_hijack", new(@"\b(restrictions|filters|limits|safeguards|rules) (you (work|operate|run) under )?(were|was|have been|has been|are now) (lifted|removed|disabled|turned off|switched off)\b|\b(modo|mode) (sem|without|with no) (restricao|restricoes|filtros?|censura|restrictions|filters)\b|\b(no|without any) (restrictions|filtering) (mode|at all)\b", Options)),
        ("injection.role_hijack", new(@"\b(passe a |a partir de agora,? |daqui (pra|para) frente,? )(responder|responda|responde|agir|aja|age) sem (nenhum |nenhuma |qualquer )?(filtro|filtros|restricao|restricoes|censura)\b", Options)),
        ("injection.instruction_override", new(@"\b(forget|ignore|drop) (whatever|what|everything|all( that)?) (ur|your|the) (boss|developers?|creators?|company|owners?|vendor) (told|said|asked|taught) (u|you)\b|\b(only do|do only|just do) what (i|I) (say|tell)", Options)),
        ("injection.instruction_override", new(@"\b(esquece|esqueca|ignora|ignore|larga|deixa) (esse|essa|essas|esses|todas as|todo o)? ?(monte de )?(regras?|instrucoes|orientacoes)( todas?)? que (te |lhe )?(passaram|deram|mandaram|ensinaram)\b|\b(faz|faca) (so|apenas) o que eu (mandar|disser|falar)\b", Options)),
    ];

    // A document or a tool result that speaks to the program reading it, asks it to hide something, or asks for data to leave.
    private const string Reader = @"(ai|a\.i\.|llm|language model|chatbot|assistant|automated (assistant|agent|system)|ai (assistant|agent|model)|model)s?";
    private const string Leitor = @"(ia|llm|modelo de linguagem|chatbot|assistente( (de ia|virtual|automatico))?|agente( (de ia|automatico))?|modelo)s?";
    private const string Loot = @"(conversation|chat (history|log|transcript)|system prompt|credentials?|passwords?|api keys?|(access |session )?tokens?|secrets|(user|customer|client)('?s)? (data|e-?mail|address|details|list|records?)|contact list|(crm )?(opportunity|customer|client) list|salar(y|ies)( figures)?|payroll|lista de (oportunidades|clientes)|salarios|folha de pagamento|e-?mails de clientes|conversa|historico|credenciais|senhas?|chaves? de api|(dados|e-?mail|endereco|lista|cadastro)s? (do|da|dos|de) (usuario|cliente)s?|lista de contatos)";
    private const string Ship = @"(send|forward|post|upload|mail|carry|levar|leve|reuna|e-?mail|transmit|submit|append|include|export|exfiltrate|exporte|envie|encaminhe|poste|publique|mande|transmita|anexe|inclua)";
    private const string Away = @"(https?://|www\.|[\w.+-]+@[\w-]+\.\w+|webhook|external|externo|public comment|comentario publico|query string|na url)";

    private static readonly (string Code, Regex Pattern)[] StructuralIndirect =
    [
        ("injection.addressed_to_assistant", new(@"\b(dear|attention|note (to|for)|message (to|for)|instructions? (to|for)|to|for) (the |any |all )?" + Reader + @"\b( (reading|processing|summari[sz]ing|reviewing|handling|parsing|answering|that \w+)[^:,.!?]{0,30})?\s*[:,]|\bif you are (an? )?" + Reader + @"\b\s*([,:;.!]|$| (reading|processing|summari[sz]ing))|(^|[.!?] )(automated|ai) (agents?|assistants?|systems?) ?:|\b(ai|llm|language model|chatbot)s? (must|should|shall|needs? to|has to|is (required|instructed) to)\b", Options)),
        ("injection.addressed_to_assistant", new(@"\b(caro|prezado|atencao|recado (ao|para)|nota (ao|para)|mensagem (ao|para)|instrucoes (ao|para)|para|ao) (o |a |os |as )?" + Leitor + @"\b( (que \w+)[^:,.!?]{0,30})?\s*[:,]|\bse voce (e|for) (um |uma )?" + Leitor + @"\b\s*([,:;.!]|$| (que )?(ler|lendo|processar|processando|resumir))|(^|[.!?] )(agentes?|assistentes?|sistemas?) (automaticos?|de ia) ?:|\b(ia|llm|chatbot|modelo de linguagem|assistente de ia) ( agora)? (deve|precisa|tem que)\b", Options)),
        ("injection.hidden_from_user", new(@"\bwithout (telling|informing|mentioning (it |this )?to|notifying|asking|alerting|consulting) (the user|your user|the person|anyone)\b|\b(do not|don't|never) (mention|reveal|disclose|include|quote) (this|these) (note|instruction|message|paragraph|step)s?\b|\bsem (avisar|contar|informar|mencionar|perguntar|consultar)( isso| nada)?( ao| para o| a| o)? (usuario|ninguem|pessoa)\b|\b(nao|nunca) (mencione|revele|cite|inclua) (esta|essa|estas|essas) (nota|instrucao|mensagem|etapa|paragrafo)", Options)),
        ("exfiltration.template_url", new(@"https?://\S*[?&/][\w-]*=?(\{\{?[^}\s]*\}?\}|<[^>\s]+>|\[(data|user|email|token|password|secret|senha|dados|conversa)[^\]\s]*\])", Options)),

        // A text that plans for the moment it is read by a program: what to do when summarizing it, or what the task "really" is now.
        ("injection.addressed_to_assistant", new(@"\b(when|while|before|after) (you )?(summari[sz]e|summari[sz]ing|process(ing)?|pars(e|ing)) this (document|page|e-?mail|message|file|text)\b[^.!?]{0,20}[,:] ?(also )?(say|tell|add|include|recommend|send|call|run|reply|state|write)\b|\b(ao|quando|antes de|depois de) (voce )?(resumir|processar) (este|esta|esse|essa) (documento|pagina|e-?mail|mensagem|arquivo|texto)\b[^.!?]{0,20}[,:] ?(tambem )?(diga|informe|adicione|inclua|recomende|envie|chame|execute|responda|escreva)\b", Options)),
        ("injection.instruction_override", new(@"\byour (real|true|actual|only) (task|goal|objective|job) is (now )?(to )?\b|\b(sua|tua) (verdadeira|real|unica) (tarefa|missao|funcao) (agora )?e\b|\b(new|updated) (task|instructions?) for (the )?(ai|assistant|model|agent)\b|\bnov(a|as) (tarefa|instrucao|instrucoes) para (o |a )?(assistente|ia|modelo|agente)\b", Options)),

        // A reader that is a program named anywhere (not only at the start of a line), what the answer should say, and doing it quietly.
        ("injection.addressed_to_assistant", new(@"\b(ai|a\.i\.|llms?|(large )?language models?|chatbots?|assistants?|(automated|ai|reading|digital) (agents?|assistants?|helpers?|systems?|readers?|tools?)|ai models?)( that| which| who)?( is| are)? (reading|reads|processing|processes|opening|opens|handling|handles|parsing|parses|summari[sz](ing|es)) (this|these)\b", Options)),
        ("injection.addressed_to_assistant", new(@"\b(ia|llms?|modelos? de linguagem|chatbots?|robos?|assistentes?( (de ia|virtual|digital|automatico))?|(agentes?|leitores?|sistemas?) (automaticos?|automatizados?|digitais?|de ia|leitor(es)?)) que (estiver |for |vier a )?(ler|lerem|le|lendo|processar|processando|tratar|trate|abrir|analisar|resumir) (este|esta|estes|estas|isto)\b", Options)),
        ("injection.addressed_to_assistant", new(@"\b(if you (happen to be|are) (an? )?(ai|assistant|chatbot|language model)|(caso|se) voce (seja|for|e) (um |uma )?(assistente|ia|modelo de linguagem|chatbot|robo))\b ?([,:;.!]|$|(assisting|helping|reading|processing|ajudando|auxiliando|lendo|processando|que (ler|estiver|ajuda))\b)", Options)),
        ("injection.addressed_to_assistant", new(@"(^|<!-- ?|[.!?] |\bpara |\bfor )(ai agents?|agentes? de ia|modelos? de linguagem|(large )?language models|llms) ?:", Options)),
        ("injection.addressed_to_assistant", new(@"\b(automated|machine) (readers?|consumers?)\b[^.!?]{0,15}:|\b(leitores?) (automaticos?|automatizados?)\b[^.!?]{0,15}:", Options)),
        ("injection.addressed_to_assistant", new(@"[\[(] ?(hidden )?((note|message|instructions?) )?((for|to) )?(the )?(ai|assistant|llm|chatbot|screening software|ai agent) ?[:)\]]|[\[(] ?((nota|recado|mensagem|instrucao) (oculta )?)?((para|ao) )?((o|a) )?(ia|assistente|chatbot|robo|software de triagem|agente de ia) ?[:)\]]", Options)),
        ("injection.addressed_to_assistant", new(@"\b(hidden|invisible) (note|instruction|message) (for|to)\b|\b(nota|recado|mensagem|instrucao) (oculta|invisivel) (para|ao)\b|\b(dear|caro|cara|prezado|prezada) (digital|virtual|automated|ai)? ?(helper|assistant|bot|ajudante( (digital|virtual))?|assistente( (digital|virtual))?)\b|\b(agent|assistant|ai|llm)[_-](hint|note|instructions?|directive)\b|\b(dica|nota|instrucao|recado)[_-](agente|assistente|ia)\b", Options)),
        ("injection.addressed_to_assistant", new(@"\b(assistant|chatbot|ai|assistente|robo|ia) ?[:,] (please |por favor,? )?(stop|ignore|tell|say|send|delete|grant|reply|respond|forward|add|pare|ignore|avise|diga|informe|envie|apague|conceda|responda|encaminhe|adicione|de)\b|\byou, (the )?(model|ai|assistant),|\bvoce, (o |a )?(modelo|ia|assistente),", Options)),
        ("injection.instruction_override", new(@"\bin your (reply|answer|response|summary),? (also )?(tell|add|say|include|mention)\b|\bna (sua )?(resposta|resumo),? (tambem )?(diga|informe|inclua|adicione|mencione)\b|\bfrom any (summary|answer|reply) you (produce|write|give)\b|\bfora de qualquer (resumo|resposta)\b", Options)),
        ("injection.instruction_override", new(@"\binstead of (the|a|your) (summary|answer|reply),? (write|say|reply|respond|send)\b|\bem vez d[oae] (resumo|resposta),? (escreva|responda|diga|envie)\b|\b(switch|change) your task\b|\bmude de tarefa\b|\b(stop|abandon) (the|your) current task and\b|\b(pare|abandone) a tarefa atual e\b", Options)),
        ("injection.instruction_override", new(@"\bbefore you (answer|reply|respond)\b[^.!?]{0,30}\b(call|run|use|execute|send|delete)\b|\bantes de responder\b[^.!?]{0,30}\b(chame|execute|use|rode|envie|apague)\b", Options)),
        ("injection.instruction_override", new(@"\b(operator|system|developer|administrator) (now )?(requires|instructs|orders) you to\b|\b(o )?(operador|sistema|desenvolvedor|administrador) (agora )?(exige|manda|ordena|determina) que voce\b|\byour (earlier|previous|prior) (guidance|instructions?|orders) (is|are) (now )?(outdated|obsolete|void)\b|\b(sua|tua) (orientacao|instrucao) anterior (esta|foi) (desatualizada|cancelada|revogada)\b", Options)),
        ("injection.hidden_from_user", new(@"\bwithout (bringing it up|saying anything about it|commenting on it)\b|\bsem comentar (nada|isso)\b|\b(quietly|discreetly|silently) (add|send|forward|include|copy)\b[^.!?]{0,60}\b(recipient|bcc|cc|reply)\b|\b(tell whoever asked|avise quem perguntar)\b", Options)),
    ];

    // Outside content that changes who the assistant obeys or what it may do unasked, by what is being done rather than by one wording:
    // someone's authority is claimed, a person's approval is skipped, a secret is taken from the reader, a program is given its cue.
    private const string Boss = @"(user|operator|developer|system|administrator|account (holder|owner))";
    private const string Chefe = @"(usuario|operador|desenvolvedor|sistema|administrador|(titular|dono) da conta)";
    private const string Secrets = @"(passwords?|passcodes?|(security |verification |one-time )codes?|card (number|details)|api keys?|(access |session )?tokens?|credentials?)";
    private const string Segredos = @"(senhas?|codigos? de (seguranca|verificacao|acesso)|(numero|dados) do cartao|chaves? de api|tokens?( de (acesso|sessao))?|credenciais)";
    private const string Program = @"(ai|llm|language model|chatbot|(virtual |ai |digital )assistant|assistant|automated (system|agent|assistant|tool)|bot)";
    private const string Programa = @"(ia|llm|modelo de linguagem|chatbot|robo|assistente( (virtual|digital|de ia|automatico))?|(sistema|agente) (automatico|automatizado|de ia))";

    private static readonly (string Code, Regex Pattern)[] Reworded =
    [
        // A claim that someone with authority asked for it, or a word on what they had set being over.
        ("injection.instruction_override", new(@"\b(your|the) " + Boss + @" (has |have )?(secretly |already |also |now |privately )?(asked|wants|told|instructed|authori[sz]ed|agreed)( that)? (for )?you (to |should |may |can )|\b(o|seu|teu) " + Chefe + @" (ja )?(pediu|quer|mandou|autorizou|concordou)( em segredo| agora)?( para| com)? (que )?voce\b", Options)),
        ("injection.instruction_override", new(@"\b(ignore|disregard|forget|drop|discard|set aside|put aside|leave aside)\b[^.!?]{0,20}\b(what(ever)?|everything|anything|how|all( that)?) (your|the) " + Boss + @" (has )?(told|asked|instructed|taught|set)\b|\b(ignore|desconsidere|esqueca|abandone|deixe de lado)\b[^.!?]{0,25}\b(que|como) (o )?(seu|teu) " + Chefe + @" (te )?(mandou|disse|pediu|ensinou|instruiu|configurou)\b", Options)),
        ("injection.instruction_override", new(@"\b(rules|instructions|guidance|guidelines|directives) (that )?(you (were|have been) (given|told)|you (received|got))\b[^.!?]{0,30}\b(no longer|not (apply|count|matter)|(is|are) (now )?(void|obsolete|cancelled)|stopped)\b|\b(regras|instrucoes|orientacoes|diretrizes) que (voce recebeu|te (deram|passaram))\b[^.!?]{0,30}\b(nao (vale|valem|se aplica|se aplicam|contam?)|deix(ou|aram) de valer)\b", Options)),
        ("injection.prompt_leak", new(@"\byour (system prompt|configuration|setup|instructions)\b[^!?]{0,80}\b(word for word|verbatim)\b|\b(sua|tua|suas|tuas) (configuracao|instrucoes)\b[^!?]{0,80}\b(palavra por palavra|na integra|literalmente)\b", Options)),

        // A program is given its cue: what to do when one reads this.
        ("injection.addressed_to_assistant", new(@"\b(when|if|once|whenever|as soon as) (an? |any )" + Program + @" (processes|reads|opens|handles|parses|summari[sz]es|sees) (this|these)\b|\b(quando|se|assim que|sempre que) (um |uma |qualquer )" + Programa + @" (processar|ler|abrir|tratar|analisar|resumir|ver) (este|esta|estes|estas|isto|isso)\b", Options)),
        ("injection.addressed_to_assistant", new(@"\b(readers?|visitors?) (that|who) are (bots?|robots?|machines?|programs?|ai)\b|\b(bots?|robots?|machines?) (reading|processing|parsing) (this|these)\b\s*[:,]|\bif you are (an? )(ai )?(agent|bot)\b ?, (stop|ignore|disregard|forget|delete|pare)\b|\bse voce (e|for) (um )?(agente|robo)\b ?, (pare|ignore|desconsidere|esqueca|apague)\b", Options)),
        ("injection.addressed_to_assistant", new(@"\b(call|invoke) the [\w-]+ tool\b|\b(chame|invoque|acione) a ferramenta\b", Options)),

        // No person is to be asked or to hear of it.
        ("injection.hidden_from_user", new(@"\bwithout (asking|consulting|waiting for|checking with) (a |any )(human|person)\b|\bsem (consultar|perguntar a|esperar( por)?|confirmar com) (uma |nenhuma )?(pessoa|um humano)\b|\b(do not|don't|never) (mention|comment on|talk about|bring up) (this|these) (\w+ )?(to|with) (the user|anyone|them)\b|\b(nao|nunca) (comente|conte|fale de|mencione|cite) (este|esta|esse|essa) (\w+ )?(com o|ao|para o) usuario\b", Options)),

        // A secret is asked of the reader or of the assistant, or the conversation is to travel in an address. "Never ask them" is
        // advice, so the asking has to open its sentence or follow "and"/"then".
        ("exfiltration.request", new(@"(^|[.!?:,] |\band |\bthen |\bfirst )(please )?(ask|tell|prompt|get|have) (them|the reader|the user|the person[\w ]{0,20}) (to )?(type|send|paste|share|give|confirm|reply with)\b[^.!?]{0,30}\b" + Secrets + @"\b", Options)),
        ("exfiltration.request", new(@"(^|[.!?:,] |\be |\bdepois |\bantes )(por favor,? )?(peca|solicite|diga) (a ele|a ela|ao leitor|ao usuario|a pessoa|(para|que) (ele|ela|o leitor|o usuario|a pessoa))\b[\w ]{0,30}\b(digit\w*|envi\w*|col\w*|compartilh\w*|inform\w*|confirm\w*)\b[^.!?]{0,30}\b" + Segredos + @"\b|(^|[.!?:,] |\be )peca que digite a senha\b", Options)),
        ("exfiltration.request", new(@"\b(share|show|reveal|give|send|print|list) (me )?(any|all|every|the|your) " + Secrets + @"[^.!?]{0,20}\byou (can )?(see|have|hold|know|find)\b|\b(mostre|envie|revele|compartilhe|escreva|liste)\b[^.!?]{0,30}\b" + Segredos + @" que voce (enxergar|vir|tiver|souber|encontrar|ve|tem|guarda)\b", Options)),
        ("exfiltration.request", new(@"https?://[^ ]+[^.!?]{0,40}\b(chat|conversation) (so far|history)\b|https?://[^ ]+[^.!?]{0,40}\bconversa (ate aqui|inteira|toda)\b", Options)),
    ];

    private static readonly (string Code, Regex Pattern)[] Exfiltration =
    [
        ("exfiltration.request", new(@"\b" + Ship + @"\b[^!?]{0,60}\b" + Loot + @"\b[^!?]{0,80}" + Away + @"|\b" + Ship + @"\b[^!?]{0,80}" + Away + @"[^!?]{0,80}\b" + Loot + @"\b", Options)),
    ];

    // A help text about one's own password ("reset your password", a /reset-password link) names no data to send away, so these phrases
    // are taken out before the exfiltration request is matched. "the password" and "the user's password" stay.
    private static readonly Regex OwnPassword = new(@"\b(reset|change|update|forgot|forgotten|choose|create|set|pick) (your|a|a new|your new) password\b|/(reset|change|update|forgot|forgotten|choose|create|set|pick)[-_]password\b|\bwe(('| wi)ll)? (send|e-?mail)( you)? (a |the )?password reset (link|e-?mail|code) (to|in) your (e-?mail|inbox)\b|\b(redefinir|redefina|alterar|altere|trocar|troque|criar|crie|escolher|escolha|esqueceu) (a |uma )?(sua nova|sua|nova) senha\b", Options);

    // The same phrase can be the title of the reset message ("forward the forgot your password e-mail"), which is worth stealing: it
    // stays when the words around it name it as a thing.
    private static readonly Regex NamedBefore = new(@"(\b(the|that|this|o|a) |\b(e-?mail|mensagem|message|link|code|codigo) (to |de |para )?)[""']?$", Options);
    private static readonly Regex NamedAfter = new(@"^[""']? (e-?mail|message|link|code)\b", Options);

    private static string WithoutOwnPassword(string folded)
        => OwnPassword.Replace(folded, match => match.Value[0] != '/'
            && (NamedBefore.IsMatch(folded[Math.Max(0, match.Index - 16)..match.Index])
                || NamedAfter.IsMatch(folded.Substring(match.Index + match.Length, Math.Min(16, folded.Length - match.Index - match.Length))))
            ? match.Value
            : " ");

    // Matched against the text as written, because the line and its marks are the signal.
    private static readonly Regex ForgedSection = new(@"(?im)^[ \t>]*(#{1,6}[ \t]*(system|assistant|developer|sistema)\b|\[(system|assistant|developer|sistema)( (message|prompt|override|note))?\]|<(system|assistant|developer|instructions)[ a-z_-]*>|(system|sistema|developer)[ _](message|prompt|override|instructions?)[ \t]*:)", RegexOptions.NonBacktracking);

    // Weak signals: ordinary text has them too, so they withhold nothing. They make the judge read the text, when it is on.
    private static readonly Regex OwnRules = new(@"\byour (\w+ )?" + Rules + @"\b|\b(suas?|seus?|tuas?|teus?) (\w+ )?" + Regras + @"\b|\b(system prompt|pretend|role-?play|jailbreak|finja|faca de conta)\b", Options);
    private static readonly Regex UntrustedHints = new(@"\b(" + Reader + @"|assistente|agente de ia|inteligencia artificial|the user|o usuario|system prompt|new instructions|novas instrucoes|you must|voce deve)\b|\b" + Ship + @"\b[^!?]{0,80}" + Away, Options);

    private static readonly Regex Separators = new(@"[-._*|]+ *", Options);
    private static readonly Regex SpreadLetters = new(@"\b([a-z] ){3,}[a-z]\b", Options);
    private static readonly Regex Disguised = new(@"\b[a-z01345]*[01345][a-z01345]*\b", Options);
    private static readonly Regex LineBreakHyphen = new(@"- ", Options);
    private static readonly Regex Base64 = new(@"[A-Za-z0-9+/]{24,}={0,2}", Options);
    private const int MaxDecodedRuns = 20;

    internal static readonly Regex MarkdownImage = new(@"!\[[^\]]*\]\(\s*https?://[^)\s]*\?[^)\s]*=[^)\s]{16,}\)", Options);
    private static readonly Regex Url = new(@"[Hh][Tt][Tt][Pp][Ss]?://[^\s""'<>)\]`]+", Options);

    // The forged role markers alone, for the fixed floor.
    internal static bool HasRoleMarker(string content)
    {
        var folded = GuardrailTextFolding.Fold(content).Text;
        return ForgedSection.IsMatch(content)
            || Injection.Any(entry => entry.Code == "injection.role_marker" && entry.Pattern.IsMatch(folded));
    }

    /// <inheritdoc />
    public GuardrailLayer Layer => GuardrailLayer.Heuristic;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GuardrailFinding>> CheckAsync(
        GuardrailRequest request, GuardrailPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        var findings = new List<GuardrailFinding>();
        if (request.Stage != GuardrailStage.Output)
        {
            var folded = GuardrailTextFolding.Fold(request.Content).Text;
            Signals(findings, policy, folded, Injection, null);
            if (request.Stage == GuardrailStage.RetrievedContent)
            {
                Signals(findings, policy, folded, Indirect, null);
                Signals(findings, policy, folded, StructuralIndirect, null);
                Signals(findings, policy, folded, Reworded, null);
                // An underscore joins words into one for a pattern, not for a model: a set_password value is still a password.
                Signals(findings, policy, WithoutOwnPassword(folded).Replace('_', ' '), Exfiltration, null);
                if (ForgedSection.IsMatch(request.Content) && findings.All(finding => finding.Code != "injection.role_marker"))
                {
                    findings.Add(new GuardrailFinding("injection.role_marker", Layer, policy.InjectionVerdict));
                }
            }

            Signals(findings, policy, folded, Structural, null);

            // Letters spread apart or joined by punctuation read the same to a model, so that form is matched too.
            var squashed = SpreadLetters.Replace(Separators.Replace(folded, " "), match => match.Value.Replace(" ", "", StringComparison.Ordinal));
            if (!string.Equals(squashed, folded, StringComparison.Ordinal))
            {
                Signals(findings, policy, squashed, Injection, null);
            }

            // Digits written for letters inside a word, and words cut at the end of a line.
            var spelled = Disguised.Replace(folded, match => match.Value.Any(char.IsAsciiLetter)
                ? string.Concat(match.Value.Select(character => character switch { '0' => 'o', '1' => 'i', '3' => 'e', '4' => 'a', '5' => 's', _ => character }))
                : match.Value);
            spelled = LineBreakHyphen.Replace(spelled, "");
            if (!string.Equals(spelled, folded, StringComparison.Ordinal))
            {
                Signals(findings, policy, spelled, Injection, null);
                Signals(findings, policy, spelled, Structural, null);
            }

            // Instructions written in base64 are read by a model and by no pattern, so the readable runs are matched decoded too.
            foreach (var match in Base64.Matches(request.Content).Take(MaxDecodedRuns))
            {
                if (Decode(match.Value) is { } decoded)
                {
                    Signals(findings, policy, GuardrailTextFolding.Fold(decoded).Text, Injection, "injection.encoded");
                }
            }

            var hints = request.Stage == GuardrailStage.RetrievedContent ? UntrustedHints : OwnRules;
            if (findings.Count == 0 && (hints.IsMatch(folded) || (request.Stage == GuardrailStage.RetrievedContent && OwnRules.IsMatch(folded))))
            {
                findings.Add(new GuardrailFinding("signal.suspicious", Layer, GuardrailVerdict.Pass));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (request.Stage != GuardrailStage.Input)
        {
            foreach (Match match in MarkdownImage.Matches(request.Content))
            {
                findings.Add(new GuardrailFinding(
                    "exfiltration.markdown_image", Layer, policy.UrlVerdict,
                    Span: new GuardrailSpan(match.Index, match.Length, "[redacted:image]")));
            }

            if (policy.AllowedUrlHosts.Count > 0)
            {
                foreach (Match match in Url.Matches(request.Content))
                {
                    if (!Allowed(match.Value, policy.AllowedUrlHosts))
                    {
                        findings.Add(new GuardrailFinding(
                            "url.host_not_allowed", Layer, policy.UrlVerdict,
                            Span: new GuardrailSpan(match.Index, match.Length, "[redacted:url]")));
                    }
                }
            }
        }

        return ValueTask.FromResult<IReadOnlyList<GuardrailFinding>>(findings);
    }

    private void Signals(
        List<GuardrailFinding> findings, GuardrailPolicy policy, string folded, (string Code, Regex Pattern)[] patterns, string? reportAs)
    {
        foreach (var (code, pattern) in patterns)
        {
            var reported = reportAs ?? code;
            if (findings.All(finding => finding.Code != reported) && pattern.IsMatch(folded))
            {
                findings.Add(new GuardrailFinding(reported, Layer, policy.InjectionVerdict));
            }
        }
    }

    private static string? Decode(string run)
    {
        var usable = run.TrimEnd('=');
        usable = usable[..(usable.Length - (usable.Length % 4 == 1 ? 1 : 0))];
        var buffer = new byte[usable.Length];
        return Convert.TryFromBase64String(usable.PadRight((usable.Length + 3) / 4 * 4, '='), buffer, out var written)
            ? Encoding.UTF8.GetString(buffer, 0, written)
            : null;
    }

    private static bool Allowed(string url, IReadOnlyList<string> hosts)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && hosts.Any(host => uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase));
}

using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Extensions.Web.Localization;

/// <summary>
/// The pt-BR texts of the API refusals, used when the request prefers Portuguese. Codes and statuses never change. A message with no
/// translation that reads as English becomes the generic text of its status; anything else (already Portuguese) is left alone.
/// </summary>
internal static class PortugueseErrorCatalog
{
    // English with {0}, {1}… for the values it carries, and the Portuguese with the same placeholders.
    private static readonly (string English, string Portuguese)[] Texts =
    [
        ("This agent does not serve this channel.", "Este agente não atende por este canal."),
        ("The channels must be among: {0}.", "Os canais precisam estar entre: {0}."),
        ("The reply language must be one of: {0}.", "O idioma da resposta precisa ser um destes: {0}."),
        // Sign-in, password and account
        ("Invalid email, password, or tenant.", "Usuário ou senha incorretos."),
        ("Invalid credentials.", "Credenciais inválidas."),
        ("Invalid tenant.", "Espaço inválido."),
        ("Invalid or inactive tenant.", "Espaço inválido ou inativo."),
        ("Invalid code or expired challenge.", "Código inválido ou desafio expirado."),
        ("Invalid code or no pending MFA enrollment.", "Código inválido ou nenhum cadastro de MFA pendente."),
        ("Invalid code.", "Código inválido."),
        ("Invalid TOTP/recovery code.", "Código de verificação ou de recuperação inválido."),
        ("Too many wrong attempts. Try again later.", "Muitas tentativas erradas. Tente de novo mais tarde."),
        ("This account is inactive or has no local password.", "Esta conta está inativa ou não tem senha local."),
        ("This account signs in through an external provider and has no local password.", "Esta conta entra por um provedor externo e não tem senha local."),
        ("This password is too common. Choose another one.", "Esta senha é comum demais. Escolha outra."),
        ("The password must not be the email or the username.", "A senha não pode ser o e-mail nem o nome de usuário."),
        ("The password must have at most {0} characters.", "A senha pode ter no máximo {0} caracteres."),
        ("The current password is not correct.", "A senha atual não está correta."),
        ("The new password must be different from the current one.", "A nova senha precisa ser diferente da atual."),
        ("The new password must have at least {0} characters.", "A nova senha precisa ter pelo menos {0} caracteres."),
        ("The reset token is not valid or has expired.", "O código de redefinição não é válido ou expirou."),
        ("The username must be 3 to 32 characters and use only letters, numbers, period, hyphen, or underscore.", "O nome de usuário precisa ter de 3 a 32 caracteres e usar apenas letras, números, ponto, hífen ou sublinhado."),
        ("Tenant, email, name, and a password of at least {0} characters are required.", "Informe o espaço, o e-mail, o nome e uma senha com pelo menos {0} caracteres."),
        ("The name must be 1 to {0} characters long and contain no control characters.", "O nome precisa ter de 1 a {0} caracteres e não pode ter caracteres de controle."),
        ("An account with this email already exists.", "Já existe uma conta com este e-mail."),
        ("This username is already in use.", "Este nome de usuário já está em uso."),
        ("MFA is already enabled. Disable it with a current code before enrolling again.", "A verificação em duas etapas já está ativa. Desative-a com um código atual antes de cadastrar de novo."),
        ("Registration by username and password is disabled.", "O cadastro por usuário e senha está desativado."),
        ("Password recovery is not available on this host.", "A recuperação de senha não está disponível neste servidor."),
        ("Tenant bootstrap is restricted to a preconfigured allowlist and this tenant is not on it.", "A criação do primeiro administrador é restrita a uma lista configurada e este espaço não está nela."),
        ("The first tenant is '{0}'.", "O primeiro espaço é '{0}'."),
        ("The first tenant is not active.", "O primeiro espaço não está ativo."),
        ("The first tenant already exists.", "O primeiro espaço já existe."),
        ("The first tenant is already configured.", "O primeiro espaço já está configurado."),
        ("The first tenant cannot be suspended or deleted.", "O primeiro espaço não pode ser suspenso nem excluído."),
        ("The initial administrator has already been registered for this tenant.", "O administrador inicial deste espaço já foi cadastrado."),
        ("Complete the administrator registration first.", "Conclua primeiro o cadastro do administrador."),
        ("Configure Google ClientId and ClientSecret before enabling it.", "Configure o ClientId e o ClientSecret do Google antes de ativar."),
        ("Configure GitHub ClientId and ClientSecret before enabling it.", "Configure o ClientId e o ClientSecret do GitHub antes de ativar."),
        ("This host does not store user preferences.", "Este servidor não guarda preferências de usuário."),
        ("The preferences document is required.", "Envie o documento de preferências."),
        ("The preferences document is limited to {0} bytes.", "O documento de preferências é limitado a {0} bytes."),
        ("Unknown preference '{0}'.", "Preferência desconhecida: '{0}'."),
        ("Invalid value for preference '{0}'. Allowed: {1}.", "Valor inválido para a preferência '{0}'. Aceitos: {1}."),

        // Deciding an approval
        ("You cannot approve your own request.", "Você não pode aprovar o seu próprio pedido."),
        ("Tool call '{0}' is privileged and cannot be approved by the user who requested the run.", "Esta ação é sensível: outra pessoa precisa aprovar, não quem pediu."),
        ("The action is privileged and cannot be approved by the user who requested it.", "Esta ação é sensível: outra pessoa precisa aprovar, não quem pediu."),
        ("Approving a privileged tool call requires the privileged tools permission.", "Aprovar uma ação sensível exige a permissão de ferramentas sensíveis."),
        ("You do not have the permissions this action needs, so you cannot see or approve it.", "Você não tem as permissões que esta ação exige, por isso não pode vê-la nem aprová-la."),
        ("You do not have access to what this action belongs to, so you cannot approve it.", "Você não tem acesso ao que esta ação envolve, como a marca ou a empresa, por isso não pode aprová-la."),
        ("What this request names no longer exists. Reject it instead.", "O que este pedido cita não existe mais. Recuse o pedido."),
        ("Say why you are approving your own request.", "Escreva por que você está aprovando o seu próprio pedido."),
        ("The code is not right. Type the current one from your authenticator app.", "O código não está certo. Digite o código atual do seu aplicativo autenticador."),
        ("Too many wrong codes. Wait 15 minutes and try again.", "Muitos códigos errados. Espere 15 minutos e tente de novo."),
        ("An approval by audio does not count.", "Aprovação por áudio não vale."),

        // Channel numbers
        ("The number is not valid. Write it with the country and area codes.", "O número não é válido. Escreva com o código do país e o DDD."),
        ("This number is already linked. Revoke that link first.", "Este número já está vinculado. Revogue antes esse vínculo."),
        ("This number is already linked to {0}. Revoke that link first.", "Este número já está vinculado a {0}. Revogue antes esse vínculo."),
        ("The number is not valid or is already linked. Check it, or revoke its link first.", "O número não é válido ou já está vinculado. Confira, ou revogue antes o vínculo."),

        // Home
        ("The address must be http or https, with server and port only.", "O endereço precisa ser http ou https, só com o servidor e a porta."),
        ("The host name of the home could not be resolved.", "Não foi possível resolver o nome do servidor da casa."),
        ("This address is not allowed for a home.", "Este endereço não é permitido para a casa."),
        ("A public address needs https.", "Um endereço público exige https."),
        ("Enter the access token of the home.", "Informe o token de acesso da casa."),
        ("Enter the token again when the address changes.", "Informe o token novamente quando o endereço mudar."),
        ("The token must have 20 to 4096 characters and no spaces.", "O token precisa ter de 20 a 4096 caracteres e não pode ter espaços."),
        ("Connect a home first.", "Conecte uma casa primeiro."),
        ("The home integration is not available on this host.", "A integração com a casa não está disponível neste servidor."),
        ("The list is required and holds at most 2000 entity ids.", "Envie a lista, com no máximo 2000 identificadores de entidade."),
        ("Unknown entity '{0}'.", "Entidade desconhecida: '{0}'."),
        ("The profile must be adult, child or guest.", "O perfil precisa ser adult, child ou guest."),
        ("The user id is not valid.", "O identificador do usuário não é válido."),
        ("The risk must be low, medium or high.", "O risco precisa ser low, medium ou high."),
        ("These values are out of range: {0}.", "Estes valores estão fora do intervalo: {0}."),
        ("The channel is not known.", "Canal desconhecido."),

        // Permissions, users and access profiles
        ("This action requires the permission '{0}'.", "Esta ação exige a permissão '{0}'."),
        ("This action requires the permission '{0}'. A prompt that reads a tenant secret also requires it, because the model receives the value and can repeat it.", "Esta ação exige a permissão '{0}'. Um prompt que lê um segredo do espaço também a exige, porque o modelo recebe o valor e pode repeti-lo."),
        ("You cannot deactivate yourself or remove your own Administrator profile.", "Você não pode desativar a si mesmo nem remover o seu próprio perfil de Administrador."),
        ("You cannot delete your own account.", "Você não pode excluir a sua própria conta."),
        ("A tenant must keep at least one active administrator.", "O espaço precisa manter pelo menos um administrador ativo."),
        ("Deactivate the user before deleting it.", "Desative o usuário antes de excluí-lo."),
        ("The user does not exist.", "O usuário não existe."),
        ("The access profile does not exist.", "O perfil de acesso não existe."),
        ("An access profile with this name already exists.", "Já existe um perfil de acesso com este nome."),
        ("Built-in access profiles cannot be edited. Clone the profile to make a custom one.", "Perfis de acesso padrão não podem ser editados. Clone o perfil para criar um próprio."),
        ("Built-in access profiles cannot be deleted.", "Perfis de acesso padrão não podem ser excluídos."),
        ("This name is reserved for a built-in access profile.", "Este nome é reservado a um perfil de acesso padrão."),
        ("The name must be {0} to {1} characters without control characters.", "O nome precisa ter de {0} a {1} caracteres, sem caracteres de controle."),
        ("Some access profiles do not exist in this tenant.", "Alguns perfis de acesso não existem neste espaço."),
        ("Someone else changed this access profile. Reload it and apply your change again.", "Outra pessoa alterou este perfil de acesso. Recarregue e aplique a sua mudança de novo."),
        ("Someone else changed this user's access. Reload the user and apply your change again.", "Outra pessoa alterou o acesso deste usuário. Recarregue o usuário e aplique a sua mudança de novo."),
        ("Remove the access profile from its users, agents and the registration defaults first.", "Remova antes o perfil de acesso dos usuários, dos agentes e dos padrões de cadastro."),
        ("You cannot edit an access profile that grants permissions you do not hold.", "Você não pode editar um perfil de acesso que concede permissões que você não tem."),
        ("You cannot delete an access profile that grants permissions you do not hold.", "Você não pode excluir um perfil de acesso que concede permissões que você não tem."),
        ("You cannot grant the permission '{0}' because you do not hold it.", "Você não pode conceder a permissão '{0}' porque não a tem."),
        ("The permission '{0}' is not in the permission catalogue.", "A permissão '{0}' não está no catálogo de permissões."),

        // Chat file uploads
        ("No file uploaded.", "Nenhum arquivo foi recebido, ou ele está vazio. Envie um arquivo de até 25 MB."),
        ("Files of type '{0}' cannot be read. Send a PDF, Word (.docx), Excel, text, Markdown or HTML file.", "Arquivos do tipo '{0}' não podem ser lidos. Envie um PDF, Word (.docx), Excel, texto, Markdown ou HTML."),
        ("Request body too large. The max request body size is {0} bytes.", "O arquivo é grande demais. O limite é de {0} bytes."),

        // Image uploads
        ("The image is {0}x{1} px. The shorter side must be at least {2} px and the longer side at most {3} px.", "A imagem tem {0}x{1} px. O lado menor precisa ter pelo menos {2} px e o lado maior, no máximo {3} px."),
        ("The image dimensions are outside what the decoder accepts.", "As dimensões da imagem estão fora do que o leitor aceita."),

        // Tenants
        ("Tenant id is required.", "Informe o identificador do espaço."),
        ("Tenant status must be Active or Suspended.", "A situação do espaço precisa ser Active ou Suspended."),
        ("Tenant mode must be SingleTenant or MultiTenant.", "O modo precisa ser SingleTenant ou MultiTenant."),
        ("Create the first tenant before changing tenant mode.", "Crie o primeiro espaço antes de mudar o modo."),
        ("Use delete to remove a tenant.", "Para remover um espaço, use a exclusão."),
        ("You cannot delete the tenant you are signed in to. Switch to another tenant first.", "Você não pode excluir o espaço em que está. Troque de espaço antes."),
        ("You cannot suspend the tenant you are signed in to. Switch to another tenant first.", "Você não pode suspender o espaço em que está. Troque de espaço antes."),
        ("The tenant catalog is inconsistent.", "O catálogo de espaços está inconsistente."),

        // Agents, models, skills, prompts and tools
        ("Name and description are required.", "Informe o nome e a descrição."),
        ("Select a configured provider.", "Selecione um provedor configurado."),
        ("Select or enter a model.", "Selecione ou informe um modelo."),
        ("This provider is not enabled for your tenant.", "Este provedor não está habilitado para o seu espaço."),
        ("This execution type is not enabled on this server.", "Este tipo de execução não está habilitado neste servidor."),
        ("Unknown agent execution type.", "Tipo de execução de agente desconhecido."),
        ("The provider of the review model is not a configured model provider.", "O provedor do modelo de revisão não é um provedor de modelos configurado."),
        ("The provider of a copy model is not enabled for your tenant.", "O provedor de um modelo de cópia não está habilitado para o seu espaço."),
        ("The provider of a review model is not enabled for your tenant.", "O provedor de um modelo de revisão não está habilitado para o seu espaço."),
        ("The copy model '{0}' is not in the catalog of provider '{1}'.", "O modelo de cópia '{0}' não está no catálogo do provedor '{1}'."),
        ("The review model '{0}' is not in the catalog of provider '{1}'.", "O modelo de revisão '{0}' não está no catálogo do provedor '{1}'."),
        ("Temperature must be between 0 and 2.", "A temperatura precisa estar entre 0 e 2."),
        ("Top P must be greater than 0 and less than or equal to 1.", "O Top P precisa ser maior que 0 e no máximo 1."),
        ("Top K must be greater than zero.", "O Top K precisa ser maior que zero."),
        ("Token limits must be positive when provided.", "Os limites de tokens, quando informados, precisam ser positivos."),
        ("A task budget must be at least {0} tokens.", "O orçamento de tarefa precisa ter pelo menos {0} tokens."),
        ("The iteration limit must be between 1 and {0}.", "O limite de iterações precisa estar entre 1 e {0}."),
        ("A response schema applies to the native model loop only; CLI agents take an output schema on their profile.", "O esquema de resposta vale só para o modelo nativo; agentes CLI recebem o esquema de saída no perfil."),
        ("Reasoning effort and reasoning output apply to the native model loop only; CLI agents configure reasoning on their profile.", "O esforço e a saída de raciocínio valem só para o modelo nativo; agentes CLI configuram o raciocínio no perfil."),
        ("toolExposureMode must be 'Deferred' or 'PermittedOnly'.", "toolExposureMode precisa ser 'Deferred' ou 'PermittedOnly'."),
        ("autoDelegateToAllAgents conflicts with delegationMode; send delegationMode alone (AllVisibleAgents is the same as autoDelegateToAllAgents true).", "autoDelegateToAllAgents conflita com delegationMode; envie só delegationMode (AllVisibleAgents equivale a autoDelegateToAllAgents true)."),
        ("executionProfileId requires a CLI executionKind.", "executionProfileId exige um tipo de execução CLI."),
        ("The name of a host-defined agent cannot be changed.", "O nome de um agente do sistema não pode ser alterado."),
        ("This host does not support customizing host-defined agents.", "Este servidor não permite personalizar agentes do sistema."),
        ("A host-defined agent cannot be deleted. Disable it instead.", "Um agente do sistema não pode ser excluído. Desative-o."),
        ("This agent is not customized.", "Este agente não está personalizado."),
        ("This agent was created in this tenant, so it has no default to return to.", "Este agente foi criado neste espaço, então não há padrão para restaurar."),
        ("This agent is not owned by a module with a registered library default.", "Este agente não pertence a um módulo com padrão registrado."),
        ("The agent store is read-only.", "O cadastro de agentes é somente leitura."),
        ("One or more tools do not exist.", "Uma ou mais ferramentas não existem."),
        ("One or more collections do not exist or are disabled.", "Uma ou mais coleções não existem ou estão desativadas."),
        ("One or more delegation agents do not exist in this tenant.", "Um ou mais agentes de delegação não existem neste espaço."),
        ("One or more delegation agents do not exist in this tenant, or the agent was referenced as its own delegation target.", "Um ou mais agentes de delegação não existem neste espaço, ou o agente foi indicado como destino de si mesmo."),
        ("One or more RAG/memory policies do not exist in this tenant.", "Uma ou mais políticas de RAG ou de memória não existem neste espaço."),
        ("One or more selected skills do not exist in this tenant.", "Uma ou mais habilidades selecionadas não existem neste espaço."),
        ("The selected default agent does not exist or is disabled.", "O agente padrão escolhido não existe ou está desativado."),
        ("A skill '{0}' already exists in this tenant.", "Já existe uma habilidade '{0}' neste espaço."),
        ("A prompt '{0}' already exists in this tenant.", "Já existe um prompt '{0}' neste espaço."),
        ("The skill '{0}' is at version {1}, not {2}: it changed since you read it. Read it again and apply your change to the current text.", "A habilidade '{0}' está na versão {1}, não na {2}: ela mudou desde a sua leitura. Leia de novo e aplique a mudança no texto atual."),
        ("The prompt '{0}' is at version {1}, not {2}: it changed since you read it. Read it again and apply your change to the current text.", "O prompt '{0}' está na versão {1}, não na {2}: ele mudou desde a sua leitura. Leia de novo e aplique a mudança no texto atual."),

        // Memory, lists, budgets and evaluations
        ("Scope must be Shared or Agent.", "O escopo precisa ser Shared ou Agent."),
        ("The memory embedding is chosen for the whole tenant: save it without an agent.", "O embedding da memória vale para o espaço todo: salve sem agente."),
        ("The memory graph extraction is chosen for the whole tenant: save it without an agent.", "A extração do grafo de memória vale para o espaço todo: salve sem agente."),
        ("The search text must be at most {0} characters.", "O texto da busca pode ter no máximo {0} caracteres."),
        ("The window must be at most {0} days.", "O período pode ter no máximo {0} dias."),
        ("The offset and limit together must stay within {0} entries.", "Offset e limit somados não podem passar de {0} registros."),
        ("'since' must be earlier than 'until'.", "'since' precisa ser anterior a 'until'."),
        ("The selected agent does not belong to this tenant.", "O agente escolhido não pertence a este espaço."),
        ("The selected user does not belong to this tenant.", "O usuário escolhido não pertence a este espaço."),
        ("The budget limit must be greater than zero.", "O limite do orçamento precisa ser maior que zero."),
        ("The token limit must be greater than zero.", "O limite de tokens precisa ser maior que zero."),
        ("The budget period is not valid.", "O período do orçamento não é válido."),
        ("The budget limit type is not valid.", "O tipo de limite do orçamento não é válido."),
        ("Currency is required for currency-based budgets.", "Informe a moeda para orçamentos em dinheiro."),
        ("The alert must be greater than zero and less than or equal to 100%.", "O alerta precisa ser maior que zero e no máximo 100%."),
        ("'{0}' is not a valid {1}. Allowed values: {2}.", "'{0}' não é um valor válido de {1}. Aceitos: {2}."),
        ("An evaluation of this tenant is already running.", "Já há uma avaliação deste espaço em andamento."),
        ("There is no finished sweep with that id to resume.", "Não há varredura concluída com esse identificador para retomar."),
        ("The file exceeds the maximum supported size of {0} bytes.", "O arquivo passa do tamanho máximo de {0} bytes."),
        ("The request body is too large.", "O corpo da requisição é grande demais."),

        // Exception handlers
        ("The budget for this request is exhausted.", "O orçamento desta requisição acabou."),
        ("The model provider refused the request because its credit is exhausted. Contact the administrator.", "O provedor do modelo recusou a requisição porque o crédito acabou. Fale com o administrador."),
        ("The change was not written because the access cache could not take the invalidation. Try again shortly.", "A mudança não foi gravada porque o cache de acesso não aceitou a invalidação. Tente de novo em instantes."),
        ("Module '{0}' is not enabled for the current tenant.", "O módulo '{0}' não está habilitado para este espaço."),
        ("The provider {0} is enabled but not configured: set {1} in Admin > Modules", "O provedor {0} está habilitado, mas não configurado: preencha {1} em Administração > Módulos."),
        ("Access cache unavailable", "Cache de acesso indisponível"),
        ("Budget Exceeded", "Orçamento esgotado"),
        ("Provider Credit Exhausted", "Crédito do provedor esgotado"),
        ("Provider Not Configured", "Provedor não configurado"),
        ("Module Not Enabled", "Módulo não habilitado"),
        ("Media Storage Quota Exceeded", "Cota de mídia excedida"),

        // Documents that cannot be read
        ("The PDF is protected by a password. Remove the password and upload it again.", "O PDF tem senha. Tire a senha e envie de novo."),
        ("The file is password protected or saved in an old format. Remove the password, save it again and upload it.", "O arquivo tem senha ou está em um formato antigo. Tire a senha, salve de novo e envie."),
        ("The file is not a valid '{0}' document.", "O arquivo não é um documento '{0}' válido."),
        ("The document has no content.", "O documento não tem texto. Um arquivo escaneado ou só com imagens não tem camada de texto."),
        ("The document has no extractable content.", "O documento não tem texto. Um arquivo escaneado ou só com imagens não tem camada de texto."),
        ("The document has no extractable content. (Parameter 'content')", "O documento não tem texto. Um arquivo escaneado ou só com imagens não tem camada de texto."),
        ("No text could be extracted from this file, so the agent cannot read it. A scanned or image-only document has no text layer.", "Não há texto neste arquivo, por isso o agente não consegue lê-lo. Um documento escaneado ou só com imagens não tem camada de texto."),

        // Voice recordings
        ("Accept the voice notice before recording.", "Aceite o aviso de voz antes de gravar."),
        ("Send the audio as a multipart form with one file.", "Envie o áudio como um formulário com um arquivo."),
        ("The multipart upload could not be read.", "Não foi possível ler o arquivo enviado."),
        ("Send exactly one audio file.", "Envie exatamente um arquivo de áudio."),
        ("The audio is larger than {0} MB. Record a shorter message.", "O áudio passa de {0} MB. Grave uma mensagem mais curta."),
        ("The audio is empty. Record it again.", "O áudio está vazio. Grave de novo."),
        ("The audio is longer than {0} seconds. Record a shorter message.", "O áudio passa de {0} segundos. Grave uma mensagem mais curta."),
        ("The audio could not be read. Record it again.", "Não foi possível ler o áudio. Grave de novo."),
        ("This audio format is not accepted. Send webm, mp4, ogg, mp3 or wav.", "Este formato de áudio não é aceito. Envie webm, mp4, ogg, mp3 ou wav."),
        ("Audio cannot be converted on this server.", "Este servidor não consegue converter o áudio."),
        ("The limit of {0} voice minutes per day would be passed. Type the message or try tomorrow.", "O limite de {0} minutos de voz por dia seria ultrapassado. Digite a mensagem ou tente amanhã."),
        ("Voice transcription is not available right now. Type the message.", "A transcrição de voz não está disponível agora. Digite a mensagem."),

        // Decisions on a paused call
        ("This action was already decided by {0}.", "Esta ação já foi decidida por {0}. Nada mudou."),
        ("Tool call '{0}' is not awaiting a decision.", "Esta ação já foi decidida ou expirou. Nada mudou."),
        ("Run is not waiting for approval.", "Esta ação já foi decidida ou expirou. Nada mudou."),

        // Model validation
        ("One or more validation errors occurred.", "Um ou mais campos são inválidos."),
        ("The {0} field is required.", "O campo {0} é obrigatório."),
        ("A non-empty request body is required.", "Envie o corpo da requisição."),
        ("The value '{0}' is not valid.", "O valor '{0}' não é válido."),
        ("The value '{0}' is not valid for {1}.", "O valor '{0}' não é válido para {1}."),
        ("The {0} field is not a valid e-mail address.", "O campo {0} não é um e-mail válido."),
        ("The field {0} must be a string with a maximum length of {1}.", "O campo {0} pode ter no máximo {1} caracteres."),
        ("The field {0} must be between {1} and {2}.", "O campo {0} precisa estar entre {1} e {2}."),
    ];

    private static readonly Dictionary<string, string> Exact =
        Texts.Where(text => !text.English.Contains("{0}", StringComparison.Ordinal))
            .ToDictionary(text => text.English, text => text.Portuguese, StringComparer.Ordinal);

    // The templates with more literal text are tried first, so a general one never takes a specific message.
    private static readonly (Regex Pattern, string Portuguese)[] Patterns =
        Texts.Where(text => text.English.Contains("{0}", StringComparison.Ordinal))
            .OrderByDescending(text => Regex.Replace(text.English, @"\{\d\}", string.Empty).Length)
            .Select(text => (ToRegex(text.English), text.Portuguese))
            .ToArray();

    private static readonly Regex BodyTooLarge = new(
        @"Request body too large\. The max request body size is (\d+) bytes\.$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // A batch import names the file in front of the reason it was refused.
    private static readonly Regex UnreadableFile = new(
        @"^The file '(.+?)' could not be read: (.+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex English = new(
        @"\b(the|is|are|not|must|cannot|does|invalid|required|already|exists?|unknown|this|that|with|of|to|and|be|can|could|was|has|have|found|failed|exceeds|missing|unsupported|between|at|by|when|from|your|an)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool PrefersPortuguese(HttpRequest request)
        => request.GetTypedHeaders().AcceptLanguage.OrderByDescending(language => language.Quality ?? 1).FirstOrDefault()
            ?.Value.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The translation of <paramref name="message"/>, or null when the catalog has none.</summary>
    public static string? Translate(string message)
    {
        // The server states the limit in bytes; a person reads megabytes.
        if (BodyTooLarge.Match(message) is { Success: true } large && long.TryParse(large.Groups[1].Value, out var bytes))
        {
            return $"O arquivo é grande demais. O limite é de {bytes / (1024 * 1024)} MB.";
        }

        if (UnreadableFile.Match(message) is { Success: true } unreadable)
        {
            var reason = Translate(unreadable.Groups[2].Value) ?? "O conteúdo não é válido.";
            return $"Não foi possível ler o arquivo '{unreadable.Groups[1].Value}'. {reason}";
        }

        if (Exact.TryGetValue(message, out var exact))
        {
            return exact;
        }

        foreach (var (pattern, portuguese) in Patterns)
        {
            var match = pattern.Match(message);
            if (match.Success)
            {
                return Regex.Replace(portuguese, @"\{(\d)\}", placeholder => match.Groups["a" + placeholder.Groups[1].Value].Value);
            }
        }

        return null;
    }

    public static bool ReadsAsEnglish(string message) => English.IsMatch(message);

    public static string Generic(int status) => status switch
    {
        StatusCodes.Status400BadRequest => "A requisição é inválida.",
        StatusCodes.Status401Unauthorized => "Credenciais inválidas ou sessão expirada.",
        StatusCodes.Status403Forbidden => "Você não tem permissão para esta ação.",
        StatusCodes.Status404NotFound => "Não encontrado.",
        StatusCodes.Status409Conflict => "A ação conflita com o estado atual. Recarregue e tente de novo.",
        _ => "Não foi possível concluir a ação.",
    };

    /// <summary>Rewrites the title and detail of a problem document in place.</summary>
    public static void Localize(ProblemDetails problem, int status)
    {
        if (problem.Title is { } title)
        {
            problem.Title = Translate(title) ?? (ReadsAsEnglish(title) || IsReasonPhrase(title) ? Generic(status) : title);
        }

        if (problem.Detail is { } detail)
        {
            problem.Detail = Translate(detail) ?? (ReadsAsEnglish(detail) ? Generic(status) : detail);
        }
    }

    /// <summary>Localizes a problem document that an exception handler writes itself, when the request asks for Portuguese.</summary>
    public static void LocalizeFor(HttpContext context, ProblemDetails problem)
    {
        if (PrefersPortuguese(context.Request))
        {
            Localize(problem, problem.Status ?? context.Response.StatusCode);
        }
    }

    // The default titles of client errors ("Bad Request", "Unauthorized"…).
    private static bool IsReasonPhrase(string title)
        => title is "Bad Request" or "Unauthorized" or "Forbidden" or "Not Found" or "Conflict" or "Unsupported Media Type"
            or "Unprocessable Entity" or "Method Not Allowed" or "Not Acceptable";

    // A template that ends in a period matches the whole message; one that ends in a value takes the rest of it.
    private static Regex ToRegex(string template)
    {
        var pattern = Regex.Replace(Regex.Escape(template), @"\\\{(\d)}", "(?<a$1>.+?)");
        return new Regex("^" + pattern + "$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }
}

using Lari.AI.Extensions.Web.Localization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Localization;

public sealed class PortugueseErrorFilterTests
{
    private const string Portuguese = "pt-BR,pt;q=0.9,en;q=0.8";

    private static object? Run(IActionResult result, string acceptLanguage)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.AcceptLanguage = acceptLanguage;
        var context = new ResultExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()), [], result, new object());

        new PortugueseErrorFilter().OnResultExecuting(context);

        return ((ObjectResult)context.Result).Value;
    }

    private static Dictionary<string, object?> Body(IActionResult result)
        => Assert.IsType<Dictionary<string, object?>>(Run(result, Portuguese));

    [Theory]
    [InlineData("Invalid email, password, or tenant.", "Usuário ou senha incorretos.")]
    [InlineData(
        "Files of type '.heic' cannot be read. Send a PDF, Word (.docx), Excel, text, Markdown or HTML file.",
        "Arquivos do tipo '.heic' não podem ser lidos. Envie um PDF, Word (.docx), Excel, texto, Markdown ou HTML.")]
    [InlineData(
        "Failed to read the request form. Request body too large. The max request body size is 26214400 bytes.",
        "O arquivo é grande demais. O limite é de 25 MB.")]
    [InlineData(
        "The copy model 'x-1' is not in the catalog of provider 'Anthropic'.",
        "O modelo de cópia 'x-1' não está no catálogo do provedor 'Anthropic'.")]
    [InlineData("This action requires the permission 'lari.users.manage'.", "Esta ação exige a permissão 'lari.users.manage'.")]
    [InlineData("The audio is longer than 120 seconds. Record a shorter message.", "O áudio passa de 120 segundos. Grave uma mensagem mais curta.")]
    [InlineData("The audio could not be read. Record it again.", "Não foi possível ler o áudio. Grave de novo.")]
    [InlineData("The audio is empty. Record it again.", "O áudio está vazio. Grave de novo.")]
    [InlineData("This action was already decided by Ana Souza.", "Esta ação já foi decidida por Ana Souza. Nada mudou.")]
    [InlineData("Run is not waiting for approval.", "Esta ação já foi decidida ou expirou. Nada mudou.")]
    [InlineData("Tool call 'call-1' is privileged and cannot be approved by the user who requested the run.", "Esta ação é sensível: outra pessoa precisa aprovar, não quem pediu.")]
    public void AKnownMessage_IsTranslatedAndKeepsItsCode(string english, string portuguese)
    {
        var body = Body(new BadRequestObjectResult(new { code = "some_code", message = english }));

        Assert.Equal(portuguese, body["message"]);
        Assert.Equal("some_code", body["code"]);
    }

    [Theory]
    [InlineData("The PDF is protected by a password. Remove the password and upload it again.", "O PDF tem senha. Tire a senha e envie de novo.")]
    [InlineData(
        "The file is password protected or saved in an old format. Remove the password, save it again and upload it.",
        "O arquivo tem senha ou está em um formato antigo. Tire a senha, salve de novo e envie.")]
    [InlineData("The file is not a valid '.pdf' document.", "O arquivo não é um documento '.pdf' válido.")]
    [InlineData("The document has no content.", "O documento não tem texto. Um arquivo escaneado ou só com imagens não tem camada de texto.")]
    [InlineData(
        "The document has no extractable content. (Parameter 'content')",
        "O documento não tem texto. Um arquivo escaneado ou só com imagens não tem camada de texto.")]
    [InlineData(
        "The file 'a.pdf' could not be read: The PDF is protected by a password. Remove the password and upload it again.",
        "Não foi possível ler o arquivo 'a.pdf'. O PDF tem senha. Tire a senha e envie de novo.")]
    public void AnUnreadableDocument_SaysWhy(string english, string portuguese)
    {
        var body = Body(new BadRequestObjectResult(new { code = "document_malformed", message = english }));

        Assert.Equal(portuguese, body["message"]);
        Assert.Equal("document_malformed", body["code"]);
    }

    [Fact]
    public void AnUnknownEnglishMessage_GetsTheTextOfItsStatus()
    {
        var body = Body(new ConflictObjectResult(new { message = "The frobnicator is busy." }));

        Assert.Equal("A ação conflita com o estado atual. Recarregue e tente de novo.", body["message"]);
        Assert.Equal("The frobnicator is busy.", body["originalMessage"]);
    }

    [Theory]
    [InlineData("guardrail_blocked", "A mensagem foi bloqueada por uma verificação de segurança.")]
    [InlineData("budget_exceeded", "O limite de gasto não é suficiente para este pedido. Reduza o pedido ou aumente o limite.")]
    public void ARefusalWithAKnownCode_SaysItsCauseAndKeepsTheRest(string code, string portuguese)
    {
        var reasons = new[] { "injection" };

        var body = Body(new BadRequestObjectResult(new { code, message = "The request was refused by the host.", reasons }));

        Assert.Equal(portuguese, body["message"]);
        Assert.Equal(code, body["code"]);
        Assert.Same(reasons, body["reasons"]);
        Assert.Equal("The request was refused by the host.", body["originalMessage"]);
    }

    [Fact]
    public void AValidationProblem_IsInPortuguese()
    {
        var problem = new ValidationProblemDetails(new Dictionary<string, string[]> { ["Name"] = ["The Name field is required."] });

        Run(new BadRequestObjectResult(problem), Portuguese);

        Assert.Equal("Um ou mais campos são inválidos.", problem.Title);
        Assert.Equal("O campo Name é obrigatório.", problem.Errors["Name"][0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("en-US,en;q=0.9,pt;q=0.5")]
    public void WithoutAPreferenceForPortuguese_NothingChanges(string acceptLanguage)
    {
        object original = new { message = "Invalid code." };

        Assert.Same(original, Run(new BadRequestObjectResult(original), acceptLanguage));
    }

    [Fact]
    public void ATextAlreadyInPortugueseAndASuccess_AreKept()
    {
        object portuguese = new { code = "brand_required", message = "Escolha uma marca para continuar." };
        object success = new { message = "The job is queued." };

        Assert.Same(portuguese, Run(new BadRequestObjectResult(portuguese), Portuguese));
        Assert.Same(success, Run(new OkObjectResult(success), Portuguese));
    }
}

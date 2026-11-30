using System.Reflection;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

public sealed class ChatLimitsControllerTests
{
    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(result).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void RequiresAnAuthenticatedUserAndIsReadOnly()
    {
        Assert.NotNull(typeof(ChatLimitsController).GetCustomAttribute<AuthorizeAttribute>());
        var methods = typeof(ChatLimitsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        var action = Assert.Single(methods);
        Assert.NotNull(action.GetCustomAttribute<HttpGetAttribute>());
    }

    [Fact]
    public void ReportsTheConfiguredLimits()
    {
        var options = new ChatInputOptions { InlineInputCharacters = 5_000, MaxInputCharacters = 20_000, PreviewCharacters = 800 };

        var body = Body(new ChatLimitsController(options).Get());

        Assert.Equal(5_000, body.GetProperty("inlineInputCharacters").GetInt32());
        Assert.Equal(20_000, body.GetProperty("maxInputCharacters").GetInt32());
        Assert.Equal(800, body.GetProperty("previewCharacters").GetInt32());
    }

    [Fact]
    public void WithoutOptionsTheHostDefaultsAreReported()
    {
        var body = Body(new ChatLimitsController().Get());

        Assert.Equal(ChatInputOptions.DefaultInlineInputCharacters, body.GetProperty("inlineInputCharacters").GetInt32());
        Assert.Equal(ChatInputOptions.DefaultMaxInputCharacters, body.GetProperty("maxInputCharacters").GetInt32());
        Assert.Equal(ChatInputOptions.DefaultPreviewCharacters, body.GetProperty("previewCharacters").GetInt32());
    }
}

using System.Reflection;
using System.Text.RegularExpressions;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Home;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Reflection;

public sealed partial class ProviderToolNameChatClientTests
{
    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex Accepted();

    [Fact]
    public async Task ADottedName_IsSentSafe_AndTheCallComesBackRegistered()
    {
        var provider = new StrictClient();
        var client = new ProviderToolNameChatClient(provider);
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(() => "x", "home.act_low"), AIFunctionFactory.Create(() => "x", "home_act_low")],
            ToolMode = ChatToolMode.RequireSpecific("home.act_low")
        };
        ChatMessage[] history = [new(ChatRole.Assistant, [new FunctionCallContent("0", "home.act_low")])];

        var response = await client.GetResponseAsync(history, options, TestContext.Current.CancellationToken);

        var call = Assert.Single(response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        Assert.Equal("home.act_low", call.Name);
        Assert.Equal(["home_act_low_2", "home_act_low"], provider.Names);
        Assert.Equal("home.act_low", options.Tools[0].Name);
        Assert.Equal("home.act_low", ((FunctionCallContent)history[0].Contents[0]).Name);

        await foreach (var update in client.GetStreamingResponseAsync(history, options, TestContext.Current.CancellationToken))
        {
            Assert.Equal("home.act_low", Assert.Single(update.Contents.OfType<FunctionCallContent>()).Name);
        }
    }

    [Fact]
    public void EveryToolOfTheFramework_HasADistinctNameProvidersAccept()
    {
        var names = typeof(HomeTools).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Select(method => method.GetCustomAttribute<LariToolAttribute>()?.Name)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var sent = names.Select(ProviderToolNameChatClient.Safe).ToList();

        Assert.NotEmpty(names);
        Assert.All(sent, name => Assert.Matches(Accepted(), name));
        Assert.Equal(sent.Count, sent.Distinct(StringComparer.Ordinal).Count());
    }

    // Refuses what a provider refuses, and calls the first tool it was offered.
    private sealed class StrictClient : IChatClient
    {
        public List<string> Names { get; private set; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [Call(messages, options)])));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [Call(messages, options)]);
        }

        private FunctionCallContent Call(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            Names = options!.Tools!.Select(tool => tool.Name).ToList();
            var used = messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Select(call => call.Name);
            var required = ((RequiredChatToolMode)options.ToolMode!).RequiredFunctionName!;
            Assert.All(Names.Concat(used).Append(required), name => Assert.Matches(Accepted(), name));
            return new FunctionCallContent("1", required);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

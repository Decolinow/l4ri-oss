using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.LiveSuites;

/// <summary>
/// The confirmation required before a live suite sends a real message (WhatsApp, Email) to the recipient the operator named,
/// shared by source. Like <see cref="LivePublicPost"/> it compares the variable to exactly <c>1</c>, is checked in the test and
/// again in the scenario before any client is built, and is satisfied in the dry run, where nothing real is sent.
/// </summary>
internal static class LiveSend
{
    /// <summary>The name of the confirmation variable of a suite.</summary>
    public static string Variable(LiveSuite suite) => LiveSuite.VariableName(suite.Provider, "ALLOW_SEND");

    /// <summary>True in the dry run and when the variable is exactly <c>1</c>.</summary>
    public static bool Allowed(LiveSuite suite) => suite.DryRun || suite.Variable("ALLOW_SEND") == "1";

    /// <summary>Skips the test unless sending is confirmed.</summary>
    public static void SkipUnlessAllowed(LiveSuite suite)
        => Assert.SkipUnless(Allowed(suite), $"Sending a real message is opt-in: set {Variable(suite)}=1 (a recipient you own).");

    /// <summary>Defense in depth for the scenario body: throws before any client is built when the confirmation is missing.</summary>
    public static void Enforce(LiveSuite suite)
    {
        if (!Allowed(suite))
        {
            throw new InvalidOperationException($"{Variable(suite)}=1 is required before a real message is sent.");
        }
    }
}

/// <summary>
/// A shared counter of the messages a provider accepted during a run (a 2xx answer), and the handler that enforces the cap:
/// once the cap is reached the next send is refused before it leaves the process. Requests the provider rejects are not counted.
/// </summary>
internal sealed class LiveAcceptedCounter(int max)
{
    private readonly object _gate = new();
    private int _accepted;

    /// <summary>The cap on accepted messages in the run.</summary>
    public int Max { get; } = max;

    /// <summary>Messages accepted so far.</summary>
    public int Accepted { get { lock (_gate) return _accepted; } }

    internal void EnsureRoom()
    {
        lock (_gate)
        {
            if (_accepted >= Max) throw new LiveScenarioException($"The run already sent its limit of {Max} real message(s); no more is sent.");
        }
    }

    internal void Add()
    {
        lock (_gate) _accepted++;
    }

    /// <summary>A handler for one handler chain that counts sends (requests whose path ends with <paramref name="sendPathSuffix"/>) against this counter.</summary>
    public DelegatingHandler CreateHandler(string sendPathSuffix) => new Limiter(this, sendPathSuffix);

    private sealed class Limiter(LiveAcceptedCounter counter, string suffix) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isSend = request.Method == HttpMethod.Post
                && request.RequestUri?.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal) == true;
            if (isSend) counter.EnsureRoom();
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (isSend && response.IsSuccessStatusCode) counter.Add();
            return response;
        }
    }
}

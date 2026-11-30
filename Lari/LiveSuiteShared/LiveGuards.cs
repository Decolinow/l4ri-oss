using System.Globalization;
using System.Text;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.LiveSuites;

/// <summary>
/// The extra guards of the live suites that touch social networks and message channels,
/// shared by source (linked into each test project, see the project file). Publishing is visible to other people, so on
/// top of the gate, the time limit and the redaction of <see cref="LiveSuite"/> these suites add: a cap on the number of
/// provider actions per run (<c>LARI_TEST_LIVE_&lt;PROVIDER&gt;_MAX_ACTIONS</c>), a hard ceiling on the HTTP requests a
/// run may send, an explicit confirmation before anything is published to a real public account, a cleanup list that never
/// throws, and a result report that records what the provider did.
/// </summary>
internal sealed class LiveActionBudget
{
    /// <summary>The HTTP requests one action may need (a Reel is a start, an upload, several status reads and a finish).</summary>
    public const int RequestsPerAction = 40;

    private readonly LiveSuite _suite;
    private readonly object _gate = new();
    private int _used;
    private int _requests;
    private static readonly AsyncLocal<bool> ExemptFlag = new();

    public LiveActionBudget(LiveSuite suite, int defaultMaxActions)
    {
        _suite = suite;
        Max = int.TryParse(suite.Variable("MAX_ACTIONS"), NumberStyles.None, CultureInfo.InvariantCulture, out var max) && max > 0
            ? max
            : defaultMaxActions;
    }

    /// <summary>The cap on provider actions in this run.</summary>
    public int Max { get; }

    /// <summary>Provider actions reserved so far.</summary>
    public int Used { get { lock (_gate) return _used; } }

    /// <summary>HTTP requests sent through handlers made by <see cref="CreateHandler"/> (cleanup requests are not counted).</summary>
    public int Requests { get { lock (_gate) return _requests; } }

    /// <summary>Adds <paramref name="actions"/> to the use so far, or throws <see cref="LiveStopException"/> when the cap would be passed.</summary>
    public void Reserve(string what, int actions)
    {
        lock (_gate)
        {
            if (_used + actions > Max)
            {
                throw new LiveStopException(
                    $"Stopped before {what}: {_used} provider actions used plus {actions} would pass the cap of {Max}. "
                    + $"Raise {LiveSuite.VariableName(_suite.Provider, "MAX_ACTIONS")} to continue.");
            }

            _used += actions;
        }
    }

    /// <summary>
    /// Runs a scenario: reserves its actions first (a stop is reported as a skip, before any request) and then runs it under
    /// the time limit and redaction of the suite. A <see cref="LiveStopException"/> thrown inside the body would be reported as a
    /// failure, which is why the reservation happens here and not there.
    /// </summary>
    public async Task RunAsync(string name, int actions, Func<LiveScenario, Task> body, double timeFactor = 1)
    {
        try
        {
            Reserve(name, actions);
        }
        catch (LiveStopException stop)
        {
            _suite.Write($"{name}: STOPPED | {stop.Message}");
            Assert.Skip(_suite.Redact(stop.Message));
        }

        await LiveXunit.RunAsync(_suite, name, 0m, body, timeFactor);
    }

    /// <summary>A handler that counts requests and refuses to send more than <see cref="Max"/> times <see cref="RequestsPerAction"/>.</summary>
    public DelegatingHandler CreateHandler() => new CountingGuard(this);

    /// <summary>Within the returned scope requests are not counted: the cleanup of a scenario must still run when the budget is spent.</summary>
    public IDisposable Exempt()
    {
        ExemptFlag.Value = true;
        return new ExemptScope();
    }

    private sealed class ExemptScope : IDisposable
    {
        public void Dispose() => ExemptFlag.Value = false;
    }

    private void CountRequest()
    {
        if (ExemptFlag.Value) return;
        lock (_gate)
        {
            if (_requests >= Max * RequestsPerAction)
            {
                throw new LiveScenarioException(
                    $"The run sent {_requests} requests, the ceiling of {Max} actions times {RequestsPerAction}; it was stopped.");
            }

            _requests++;
        }
    }

    private sealed class CountingGuard(LiveActionBudget budget) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            budget.CountRequest();
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>The confirmation required before anything is published to a real public account.</summary>
internal static class LivePublicPost
{
    /// <summary>The name of the confirmation variable of a suite.</summary>
    public static string Variable(LiveSuite suite) => LiveSuite.VariableName(suite.Provider, "ALLOW_PUBLIC_POST");

    /// <summary>True in the dry run (nothing real is published) and when the variable is exactly <c>1</c>.</summary>
    public static bool Allowed(LiveSuite suite) => suite.DryRun || suite.Variable("ALLOW_PUBLIC_POST") == "1";

    /// <summary>Skips the test unless the publication is confirmed. Call it in the test and again in the scenario method.</summary>
    public static void SkipUnlessAllowed(LiveSuite suite)
        => Assert.SkipUnless(Allowed(suite), $"Publishing to a real account is opt-in: set {Variable(suite)}=1 (a test account that nobody follows).");

    /// <summary>Defense in depth for the scenario body: throws before any client is used when the confirmation is missing.</summary>
    public static void Enforce(LiveSuite suite)
    {
        if (!Allowed(suite))
        {
            throw new InvalidOperationException($"{Variable(suite)}=1 is required before anything is published to a real account.");
        }
    }
}

/// <summary>
/// Removals to run at the end of a scenario. It runs in a <c>finally</c> with its own short deadline (the scenario token may
/// already be cancelled), is not counted against the action budget, and never throws: an object that could not be removed
/// is reported by its placeholder.
/// </summary>
internal sealed class LiveCleanup(LiveActionBudget? budget = null)
{
    private readonly List<(string Placeholder, Func<CancellationToken, Task<bool>> Remove)> _items = [];

    /// <summary>Registers a removal; <paramref name="remove"/> returns true when the object is gone.</summary>
    public void Add(string placeholder, Func<CancellationToken, Task<bool>> remove) => _items.Add((placeholder, remove));

    /// <summary>Number of registered removals not yet run.</summary>
    public int Pending => _items.Count;

    /// <summary>Runs every removal (last registered first) and returns the placeholders that are still present.</summary>
    public async Task<IReadOnlyList<string>> RunAsync(LiveSuite suite, double seconds = 30)
    {
        using var exempt = budget?.Exempt();
        var leftovers = new List<string>();
        var items = _items.ToArray();
        _items.Clear();
        for (var i = items.Length - 1; i >= 0; i--)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            try
            {
                if (!await items[i].Remove(limit.Token).ConfigureAwait(false)) leftovers.Add(items[i].Placeholder);
            }
            catch (Exception ex)
            {
                suite.Write($"cleanup of {items[i].Placeholder} failed: {ex.GetType().Name}");
                leftovers.Add(items[i].Placeholder);
            }
        }

        foreach (var leftover in leftovers) suite.Write($"LEFTOVER {leftover}: remove it by hand");
        return leftovers;
    }
}

/// <summary>
/// The result report of a run: what the provider actually did for each step, recorded as observations instead of assertions
/// where the behavior is not established. Lines are redacted, go to the scenario notes and, when
/// <c>LARI_TEST_LIVE_&lt;PROVIDER&gt;_REPORT_FILE</c> names a file, are appended to it as a Markdown table row. Never put ids,
/// URLs or tokens in a value: use lengths, states and codes.
/// </summary>
internal sealed class LiveReport(LiveSuite suite)
{
    private readonly List<string> _lines = [];

    /// <summary>The rows recorded so far, as <c>step | observation | value</c>.</summary>
    public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToArray(); } }

    /// <summary>Records one observation on the scenario result line and in the report.</summary>
    public void Observe(LiveScenario scenario, string step, string observation, string value)
    {
        scenario.Note($"{observation}={value}");
        var row = suite.Redact($"| {step} | {observation} | {value.Replace('|', '/')} |");
        lock (_lines) _lines.Add(row);
        var path = suite.Variable("REPORT_FILE");
        if (path is null) return;
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.AppendAllText(path, row + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            suite.Write($"the report file could not be written: {ex.GetType().Name}");
        }
    }

    /// <summary>Records the stable code and the redacted, shortened message of a failure the provider returned, never the full text.</summary>
    public void ObserveFailure(LiveScenario scenario, string step, string observation, string? code, string? message)
        => Observe(scenario, step, observation, $"code={code ?? "none"}; message={Shorten(suite.Redact(message))}");

    private static string Shorten(string text)
    {
        // A provider error can name an object (a duplicate-content error may name the original post): long digit runs are masked.
        var single = System.Text.RegularExpressions.Regex.Replace(text.Replace('\r', ' ').Replace('\n', ' '), @"\d{9,}", "[number]");
        return single.Length <= 160 ? single : single[..160] + "...";
    }
}

using System.Text.RegularExpressions;

namespace Lari.AI.LiveSuites;

/// <summary>What the <see cref="LiveHeaderProbe"/> handlers of one run saw: rate-limit header names with short numeric values, and statuses.</summary>
internal sealed partial class LiveHeaderLog
{
    private readonly SortedSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<int> _statuses = [];

    /// <summary>The distinct <c>name=value</c> pairs of rate-limit headers seen, sorted, at most 16.</summary>
    public IReadOnlyList<string> Headers { get { lock (_seen) return _seen.ToArray(); } }

    /// <summary>The HTTP statuses of the responses, in order.</summary>
    public IReadOnlyList<int> Statuses { get { lock (_seen) return _statuses.ToArray(); } }

    internal void Add(HttpResponseMessage response)
    {
        lock (_seen)
        {
            _statuses.Add((int)response.StatusCode);
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                var value = string.Join(",", header.Value);
                if (_seen.Count < 16 && NamePattern().IsMatch(header.Key) && ValuePattern().IsMatch(value))
                {
                    _seen.Add($"{header.Key.ToLowerInvariant()}={value}");
                }
            }
        }
    }

    [GeneratedRegex("rate|limit|remaining|reset|retry-after|quota", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[0-9][0-9:.,;/ -]{0,23}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValuePattern();
}

/// <summary>
/// Observes the rate-limit headers of the responses (names and short numeric values only, never a body) so the live run can
/// record them although the adapters do not expose headers. Build one per handler chain of a dependency injection container;
/// they share one <see cref="LiveHeaderLog"/>. Shared by source.
/// </summary>
internal sealed class LiveHeaderProbe(LiveHeaderLog log) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        log.Add(response);
        return response;
    }
}

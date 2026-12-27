using System.Reflection;
using Neo4j.Driver;

namespace Lari.AI.Runtime.Tests.Retrieval.Infrastructure;

/// <summary>A driver that records every statement and its parameters and answers with the rows the test gives (no server).</summary>
internal sealed class RecordingNeo4j
{
    public List<(string Query, object? Parameters)> Statements { get; } = [];
    public int WriteTransactions { get; private set; }

    /// <summary>The rows of a statement; none by default.</summary>
    public Func<string, IReadOnlyList<Dictionary<string, object>>> Rows { get; set; } = _ => [];

    public IDriver Driver { get; }

    public RecordingNeo4j()
    {
        var runner = Proxy<IAsyncQueryRunner>((method, args) => method.Name == "RunAsync"
            ? Run((string)args[0]!, args.Length > 1 ? args[1] : null)
            : null);
        var session = Proxy<IAsyncSession>((method, args) =>
        {
            switch (method.Name)
            {
                case "ExecuteReadAsync":
                    return ((Delegate)args[0]!).DynamicInvoke(runner);
                case "ExecuteWriteAsync":
                    WriteTransactions++;
                    return ((Delegate)args[0]!).DynamicInvoke(runner);
                case "RunAsync":
                    return Run((string)args[0]!, null);
                case "DisposeAsync":
                    return ValueTask.CompletedTask;
                default:
                    return null;
            }
        });
        Driver = Proxy<IDriver>((method, _) => method.Name == "AsyncSession" ? session : null);
    }

    private Task<IResultCursor> Run(string query, object? parameters)
    {
        Statements.Add((query, parameters));
        return Task.FromResult(Cursor(Rows(query)));
    }

    private static IResultCursor Cursor(IReadOnlyList<Dictionary<string, object>> rows)
    {
        var records = rows.Select(row => Proxy<IRecord>((method, args) => method.Name == "get_Item" && args[0] is string key ? row[key] : null)).ToList();
        var position = -1;
        return Proxy<IResultCursor>((method, _) => method.Name switch
        {
            "FetchAsync" => Task.FromResult(++position < records.Count),
            "PeekAsync" => Task.FromResult(position + 1 < records.Count ? records[position + 1] : null),
            "get_Current" => records[position],
            "GetAsyncEnumerator" => Enumerate(records),
            "ConsumeAsync" => Task.FromResult<IResultSummary>(null!),
            _ => null
        });
    }

    private static async IAsyncEnumerator<IRecord> Enumerate(IEnumerable<IRecord> records)
    {
        await Task.CompletedTask;
        foreach (var record in records) yield return record;
    }

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        var proxy = DispatchProxy.Create<T, Forwarder>();
        ((Forwarder)(object)proxy).Handler = invoke;
        return proxy;
    }

    public class Forwarder : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args ?? []);
    }
}

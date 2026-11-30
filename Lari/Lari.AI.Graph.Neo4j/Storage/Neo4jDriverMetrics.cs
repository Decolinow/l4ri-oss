using System.Diagnostics;
using System.Reflection;
using Lari.AI.Core.Observability.Domain;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// Times every Neo4j call into <c>lari.store.duration</c> and <c>lari.store.errors</c> (<c>store=neo4j</c>, <c>collection_group=retrieval</c>) at the
/// one place all the Neo4j stores share: the <see cref="IDriver"/>. <see cref="Wrap"/> returns a proxy of the driver whose sessions are proxies
/// too; a session's <c>ExecuteReadAsync</c> (command <c>read</c>), <c>ExecuteWriteAsync</c> (<c>write</c>) and <c>RunAsync</c> (<c>run</c>) are timed
/// from the call to the end of the returned task, and every other member is forwarded untouched. A <c>run</c> ends when the server answers the
/// query, not when the caller has read the result stream; a transaction's own queries are inside its <c>read</c> or <c>write</c>. The commands
/// are the fixed list <see cref="StoreMetricLabels.Neo4jCommands"/>; no query text, label or tenant is ever a label.
/// </summary>
public static class Neo4jDriverMetrics
{
    private const string Group = "retrieval";

    /// <summary>Wraps <paramref name="driver"/> (an already wrapped driver is returned as it is).</summary>
    public static IDriver Wrap(IDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        if (driver is MeteringProxy)
        {
            return driver;
        }

        var proxy = DispatchProxy.Create<IDriver, MeteringProxy>();
        ((MeteringProxy)(object)proxy).Initialize(driver, isSession: false);
        return proxy;
    }

    /// <summary>The label of a session method, or null when the method is not timed.</summary>
    internal static string? CommandOf(string methodName) => methodName switch
    {
        "ExecuteReadAsync" or "ReadTransactionAsync" => "read",
        "ExecuteWriteAsync" or "WriteTransactionAsync" => "write",
        "RunAsync" => "run",
        _ => null
    };

    private static void Record(string command, long started, Task task)
        => StoreMetrics.Record(StoreMetrics.StoreNeo4j, command, Group, Stopwatch.GetElapsedTime(started), failed: task.IsFaulted);

    // DispatchProxy needs a public, non-sealed type with a public parameterless constructor; the instance is also an IDriver or an
    // IAsyncSession by the interface it was created for.
    /// <summary>
    /// The <see cref="DispatchProxy"/> that <see cref="Wrap"/> creates for the driver and for each of its sessions. It is public only
    /// because <see cref="DispatchProxy.Create{T, TProxy}"/> requires a public proxy type; use <see cref="Wrap"/> instead of creating it.
    /// </summary>
    public class MeteringProxy : DispatchProxy
    {
        private object? _inner;
        private bool _isSession;

        internal void Initialize(object inner, bool isSession)
        {
            _inner = inner;
            _isSession = isSession;
        }

        /// <summary>
        /// Forwards the call to the wrapped driver or session. On a session, a call to a timed method (<c>read</c>, <c>write</c> and
        /// <c>run</c>, see <see cref="Neo4jDriverMetrics"/>) is recorded when its task ends, as failed when the task is faulted (a cancelled task is
        /// not counted as failed), or immediately as failed when the call throws before returning a task. On the driver, <c>AsyncSession</c>
        /// returns a metering proxy of the session. The caller always receives the original result or exception.
        /// </summary>
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            var command = _isSession ? CommandOf(targetMethod.Name) : null;
            var started = Stopwatch.GetTimestamp();
            object? result;
            try
            {
                result = targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                if (command is not null)
                {
                    StoreMetrics.Record(StoreMetrics.StoreNeo4j, command, Group, Stopwatch.GetElapsedTime(started), failed: true);
                }

                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }

            // The driver hands out sessions: they are the ones that are timed.
            if (!_isSession && targetMethod.Name == "AsyncSession" && result is IAsyncSession session)
            {
                var proxy = DispatchProxy.Create<IAsyncSession, MeteringProxy>();
                ((MeteringProxy)(object)proxy).Initialize(session, isSession: true);
                return proxy;
            }

            if (command is not null && result is Task task)
            {
                // Observes the end of the task without changing it: the caller still awaits the original task and sees its exception.
                _ = task.ContinueWith(
                    static (finished, state) => Record((string)((object[])state!)[0], (long)((object[])state)[1], finished),
                    new object[] { command, started },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            return result;
        }
    }
}

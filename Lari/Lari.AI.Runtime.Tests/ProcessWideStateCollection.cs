using Xunit;

namespace Lari.AI.Runtime.Tests;

/// <summary>
/// Test classes that change state the whole process shares (the <c>HTTP_PROXY</c> environment variable that every default <c>HttpClient</c> reads, the standard
/// error stream) belong here. A collection with parallelization disabled runs while no other test of the assembly runs, so
/// the change cannot leak into a test that builds an <c>HttpClient</c>, starts a child process or writes to the console at
/// that moment. Classes in the same collection never run in parallel with each other either.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideStateCollection
{
    /// <summary>The collection name used in <c>[Collection(...)]</c>.</summary>
    public const string Name = "ProcessWideState";
}

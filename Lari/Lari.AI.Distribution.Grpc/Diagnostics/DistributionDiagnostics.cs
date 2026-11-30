using System.Diagnostics;

namespace Lari.AI.Distribution.Grpc.Diagnostics;

/// <summary>
/// OpenTelemetry <see cref="ActivitySource"/> for the Distribution gRPC
/// transport, following the same conventions as
/// <c>Lari.AI.Runtime.LariDiagnostics</c>: a static source named after the
/// library, one span per <c>InvokeModule</c>/<c>QueryControlPlane</c> call on
/// <em>both</em> sides, tagged with <c>lari.distribution.target</c>. Hosts
/// register this source name with <c>Lari.AI.Observability.OpenTelemetry</c>'s
/// <c>AddLariOpenTelemetry(additionalActivitySources: [DistributionDiagnostics.ServiceName])</c>.
/// Client-side spans use <see cref="ActivityKind.Client"/> and the server side
/// <see cref="ActivityKind.Server"/>, so outbound/inbound call pairs link
/// through the ambient trace context even when the two planes are separate
/// processes. When no listener is active these are no-ops — the data plane
/// never depends on telemetry.
/// </summary>
public static class DistributionDiagnostics
{
    /// <summary>The name of the activity source: <c>Lari.AI.Distribution.Grpc</c>.</summary>
    public const string ServiceName = "Lari.AI.Distribution.Grpc";

    /// <summary>The activity source the spans are started from.</summary>
    public static readonly ActivitySource ActivitySource = new(ServiceName);

    /// <summary>Control-plane side, outbound unary <c>InvokeModule</c>.</summary>
    public static Activity? StartInvokeModule(string targetName, string capability, string operation)
    {
        var activity = ActivitySource.StartActivity("ModuleInvocation", ActivityKind.Client);
        TagCall(activity, targetName, capability, operation);
        return activity;
    }

    /// <summary>Control-plane side, outbound streaming <c>InvokeModule</c>.</summary>
    public static Activity? StartInvokeModuleStream(string targetName, string capability, string operation)
    {
        var activity = ActivitySource.StartActivity("ModuleInvocation.Stream", ActivityKind.Client);
        TagCall(activity, targetName, capability, operation);
        return activity;
    }

    /// <summary>Module-plane side, inbound unary <c>InvokeModule</c>.</summary>
    public static Activity? StartServerInvokeModule(string targetName, string capability, string operation)
    {
        var activity = ActivitySource.StartActivity("ModuleInvocation", ActivityKind.Server);
        TagCall(activity, targetName, capability, operation);
        return activity;
    }

    /// <summary>Module-plane side, inbound streaming <c>InvokeModule</c>.</summary>
    public static Activity? StartServerInvokeModuleStream(string targetName, string capability, string operation)
    {
        var activity = ActivitySource.StartActivity("ModuleInvocation.Stream", ActivityKind.Server);
        TagCall(activity, targetName, capability, operation);
        return activity;
    }

    /// <summary>Module-plane side, outbound <c>QueryControlPlane</c>.</summary>
    public static Activity? StartControlPlaneQuery(string targetName, string capability, string queryName)
    {
        var activity = ActivitySource.StartActivity("ControlPlaneQuery", ActivityKind.Client);
        TagQuery(activity, targetName, capability, queryName);
        return activity;
    }

    /// <summary>Control-plane side, inbound <c>QueryControlPlane</c>.</summary>
    public static Activity? StartServerControlPlaneQuery(string targetName, string capability, string queryName)
    {
        var activity = ActivitySource.StartActivity("ControlPlaneQuery", ActivityKind.Server);
        TagQuery(activity, targetName, capability, queryName);
        return activity;
    }

    private static void TagCall(Activity? activity, string targetName, string capability, string operation)
    {
        activity?.SetTag("lari.distribution.target", targetName);
        activity?.SetTag("lari.distribution.capability", capability);
        activity?.SetTag("lari.distribution.operation", operation);
    }

    private static void TagQuery(Activity? activity, string targetName, string capability, string queryName)
    {
        activity?.SetTag("lari.distribution.target", targetName);
        activity?.SetTag("lari.distribution.capability", capability);
        activity?.SetTag("lari.distribution.query", queryName);
    }
}

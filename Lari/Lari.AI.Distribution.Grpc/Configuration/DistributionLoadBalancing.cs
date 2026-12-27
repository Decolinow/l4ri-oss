namespace Lari.AI.Distribution.Grpc.Configuration;

/// <summary>How the calls of an outbound channel are spread over the addresses of an endpoint.</summary>
public enum DistributionLoadBalancing
{
    /// <summary>One connection per endpoint: behind a single virtual address every call reaches the same replica.</summary>
    None,

    /// <summary>
    /// Every address the endpoint name resolves to gets a connection and calls take turns. It needs a name that resolves to each
    /// replica, such as a Kubernetes headless service.
    /// </summary>
    RoundRobin
}

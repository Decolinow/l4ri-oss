namespace Lari.AI.Channels.Grpc.Endpoints;

/// <summary>Lookup of the execution endpoints that clients can call by name.</summary>
public interface IGrpcEndpointRegistry
{
    /// <summary>Adds an endpoint; a duplicate or blank name is rejected.</summary>
    void Register(IGrpcAgentExecutionEndpoint endpoint);
    /// <summary>Finds an endpoint by name.</summary>
    bool TryGet(string name, out IGrpcAgentExecutionEndpoint endpoint);
    /// <summary>Returns all registered endpoints.</summary>
    IReadOnlyList<IGrpcAgentExecutionEndpoint> List();
}

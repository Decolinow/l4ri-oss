using Google.Protobuf;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Grpc.Protos;

namespace Lari.AI.Distribution.Grpc.Application;

/// <summary>Pure mapping between wire-agnostic Distribution contracts and generated proto types.</summary>
internal static class GrpcMappingExtensions
{
    public static DistTenantClaim ToProto(this TenantClaim claim)
        => new()
        {
            TenantId = claim.TenantId,
            Capability = claim.Capability,
            Operation = claim.Operation,
            TargetName = claim.TargetName,
            ExpiresAt = claim.ExpiresAt.ToString("O"),
            Nonce = claim.Nonce,
            Signature = claim.Signature,
        };

    public static TenantClaim ToContract(this DistTenantClaim claim)
        => new(
            claim.TenantId,
            claim.Capability,
            claim.Operation,
            claim.TargetName,
            DateTimeOffset.Parse(claim.ExpiresAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
            claim.Nonce,
            claim.Signature);

    public static DistInvokeRequest ToProto(this ModuleInvocationRequest request)
        => new()
        {
            TenantId = request.TenantId,
            Capability = request.Capability,
            Operation = request.Operation,
            CorrelationId = request.CorrelationId,
            Payload = ByteString.CopyFrom(request.Payload.Span),
            Claim = request.Claim.ToProto(),
        };

    public static ModuleInvocationRequest ToContract(this DistInvokeRequest request)
        => new(
            request.TenantId,
            request.Capability,
            request.Operation,
            request.CorrelationId,
            request.Claim.ToContract(),
            request.Payload.Memory);

    public static DistInvokeResponse ToProto(this ModuleInvocationResponse response)
        => new()
        {
            CorrelationId = response.CorrelationId,
            Success = response.Success,
            Payload = ByteString.CopyFrom(response.Payload.Span),
            ErrorCode = response.ErrorCode ?? string.Empty,
            ErrorMessage = response.ErrorMessage ?? string.Empty,
        };

    public static ModuleInvocationResponse ToContract(this DistInvokeResponse response)
        => new(
            response.CorrelationId,
            response.Success,
            response.Payload.Memory,
            string.IsNullOrEmpty(response.ErrorCode) ? null : response.ErrorCode,
            string.IsNullOrEmpty(response.ErrorMessage) ? null : response.ErrorMessage);

    public static DistInvokeChunk ToProto(this ModuleInvocationChunk chunk)
        => new()
        {
            CorrelationId = chunk.CorrelationId,
            Sequence = chunk.Sequence,
            IsFinal = chunk.IsFinal,
            Payload = ByteString.CopyFrom(chunk.Payload.Span),
        };

    public static ModuleInvocationChunk ToContract(this DistInvokeChunk chunk)
        => new(chunk.CorrelationId, chunk.Sequence, chunk.IsFinal, chunk.Payload.Memory);

    public static DistQueryRequest ToProto(this ControlPlaneQueryRequest request)
    {
        var proto = new DistQueryRequest
        {
            TenantId = request.TenantId,
            Capability = request.Capability,
            TargetName = request.TargetName,
            QueryName = request.QueryName,
            Claim = request.Claim.ToProto(),
        };
        foreach (var (key, value) in request.Parameters)
        {
            proto.Parameters[key] = value;
        }

        return proto;
    }

    public static ControlPlaneQueryRequest ToContract(this DistQueryRequest request)
        => new(
            request.TenantId,
            request.Capability,
            request.TargetName,
            request.QueryName,
            request.Claim.ToContract(),
            request.Parameters);

    public static DistQueryResponse ToProto(this ControlPlaneQueryResponse response)
        => new()
        {
            Success = response.Success,
            Payload = ByteString.CopyFrom(response.Payload.Span),
            ErrorCode = response.ErrorCode ?? string.Empty,
            ErrorMessage = response.ErrorMessage ?? string.Empty,
        };

    public static ControlPlaneQueryResponse ToContract(this DistQueryResponse response)
        => new(
            response.Success,
            response.Payload.Memory,
            string.IsNullOrEmpty(response.ErrorCode) ? null : response.ErrorCode,
            string.IsNullOrEmpty(response.ErrorMessage) ? null : response.ErrorMessage);
}

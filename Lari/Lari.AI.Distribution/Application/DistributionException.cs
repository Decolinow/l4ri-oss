namespace Lari.AI.Distribution.Application;

/// <summary>Base type for typed Distribution transport/protocol failures.</summary>
public class DistributionException : Exception
{
    /// <summary>One of the <see cref="Contracts.DistributionErrorCode"/> values that classifies the failure.</summary>
    public string ErrorCode { get; }

    /// <summary>Creates the exception.</summary>
    /// <param name="errorCode">The stable error code, normally a <see cref="Contracts.DistributionErrorCode"/> constant.</param>
    /// <param name="message">The human-readable message.</param>
    public DistributionException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}

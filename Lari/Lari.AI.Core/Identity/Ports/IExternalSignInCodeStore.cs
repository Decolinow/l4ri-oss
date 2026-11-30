using Lari.AI.Core.Identity.Authentication;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the single-use codes of external sign-ins.</summary>
public interface IExternalSignInCodeStore
{
    /// <summary>Stores the code.</summary>
    ValueTask SetAsync(
        ExternalSignInCode code,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the code and removes it so it cannot be redeemed twice; <c>null</c> when there is none.
    /// </summary>
    ValueTask<ExternalSignInCode?> RedeemAsync(
        string codeHash,
        CancellationToken cancellationToken = default);
}

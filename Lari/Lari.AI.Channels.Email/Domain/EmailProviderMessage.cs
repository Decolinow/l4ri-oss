namespace Lari.AI.Channels.Email.Domain;

/// <summary>One plain-text email as handed to the provider client.</summary>
/// <param name="FromAddress">Verified sender address.</param>
/// <param name="FromName">Sender display name.</param>
/// <param name="ToAddress">Recipient address.</param>
/// <param name="Subject">Subject line.</param>
/// <param name="TextBody">Plain-text body.</param>
public sealed record EmailProviderMessage(
    string FromAddress,
    string FromName,
    string ToAddress,
    string Subject,
    string TextBody);

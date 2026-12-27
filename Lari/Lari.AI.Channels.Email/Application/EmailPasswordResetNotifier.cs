using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Email.Domain;
using Lari.AI.Channels.Email.Ports;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Email.Application;

/// <summary>
/// Sends the set-password link by e-mail. The link is built on the configured console address, never on the address a request
/// came in on, and carries tenant and token in the fragment, which no server receives.
/// </summary>
public sealed class EmailPasswordResetNotifier(
    IEmailProviderClient provider, IOptions<EmailOptions> options, string consoleUrl) : IPasswordResetNotifier
{
    /// <inheritdoc />
    public async Task SendAsync(PasswordResetNotification notification, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var link = $"{consoleUrl.TrimEnd('/')}/reset-password#tenant={Uri.EscapeDataString(notification.TenantId)}&token={Uri.EscapeDataString(notification.Token)}";
        var sender = options.Value;
        var result = await provider.SendAsync(
            new EmailProviderMessage(
                sender.FromAddress, sender.FromName, notification.Email, "Set your password / Crie sua senha",
                $"{notification.DisplayName},\n\nSet your password with this link. It works once.\nCrie sua senha por este link. Ele funciona uma vez.\n\n{link}\n"),
            $"password-reset-{Guid.CreateVersion7():N}",
            cancellationToken);
        if (!result.IsSuccess)
        {
            // Only the code: the provider text may quote the address.
            throw new InvalidOperationException($"The message was not sent ({result.ErrorCode}).");
        }
    }
}

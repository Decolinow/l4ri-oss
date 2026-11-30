using System.Net.Http.Json;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Ports;
using Lari.AI.Social.Ports;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.LinkedIn.Infrastructure;

/// <summary>
/// Publishes a text post with <c>POST /v2/ugcPosts</c> (public visibility, no media). Every failure is returned as a <see cref="PublishResult"/>; the client does not throw for provider or transport problems.
/// </summary>
/// <remarks>
/// A request that may have reached LinkedIn but got no usable answer (timeout, a connection failure after sending) is <c>outcome_unknown</c> and not retryable, because a repeat could post twice; a 5xx is not retryable for the same reason.
/// A failure that provably never left the machine is a retryable transport error.
/// </remarks>
/// <param name="httpClient">Client pointed at the LinkedIn API base address.</param>
/// <param name="options">Source of the host token, author URN, API version and per-call timeout.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token and author.</param>
public sealed class LinkedInApiClient(
    HttpClient httpClient,
    IOptions<LinkedInOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null) : ILinkedInClient
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly LinkedInOptions _options = options.Value;

    /// <summary>Publishes the caption as a UGC text post.</summary>
    /// <remarks>
    /// Failures before any request: <c>channel_account_not_authorized</c> (selected account without credential), <c>provider_not_configured</c> (no token or author URN), <c>media_not_supported</c> (any media key) and <c>empty_caption</c>.
    /// For a selected account the author is the <c>externalAccountId</c> metadata or the credential's external account id. The post id is read from the <c>x-restli-id</c> response header and must be a post URN, otherwise <c>invalid_publish_response</c> (outcome unknown).
    /// The idempotency key is sent as <c>X-Lari-Idempotency-Key</c>; this client does not rely on LinkedIn honouring it.
    /// </remarks>
    /// <param name="content">The content to publish; only the caption is sent.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result with the post URN, or a classified failure.</returns>
    public async Task<PublishResult> PublishAsync(PublishableContent content, string idempotencyKey, CancellationToken cancellationToken)
    {
        var accessToken = _options.AccessToken;
        var authorUrn = _options.AuthorUrn;
        if (PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, content.TenantId, content.Network, content.PlatformMetadata, cancellationToken);
            if (credential is null)
            {
                return PublishResult.Failure(
                    "channel_account_not_authorized",
                    "The selected LinkedIn account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
            authorUrn = PublishingAccountMetadata.GetExternalAccountId(content) ?? credential.Account.ExternalAccountId;
        }

        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(authorUrn))
        {
            return PublishResult.Failure("provider_not_configured", "The LinkedIn adapter requires an access token and an author URN.");
        }

        if (content.MediaStorageKeys.Count > 0)
        {
            return PublishResult.Failure("media_not_supported", "LinkedIn publishing requires a public-media upload bridge; storage keys cannot be published directly.");
        }

        if (string.IsNullOrWhiteSpace(content.Caption))
        {
            return PublishResult.Failure("empty_caption", "A LinkedIn post must contain text.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v2/ugcPosts")
        {
            Content = JsonContent.Create(new
            {
                author = authorUrn,
                lifecycleState = "PUBLISHED",
                // The UGC Posts API names these members with dots, which an anonymous object cannot express.
                specificContent = new Dictionary<string, object>
                {
                    ["com.linkedin.ugc.ShareContent"] = new
                    {
                        shareCommentary = new { text = content.Caption },
                        shareMediaCategory = "NONE"
                    }
                },
                visibility = new Dictionary<string, string>
                {
                    ["com.linkedin.ugc.MemberNetworkVisibility"] = "PUBLIC"
                }
            })
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-Restli-Protocol-Version", "2.0.0");
        request.Headers.Add("LinkedIn-Version", _options.ApiVersion);
        request.Headers.Add("X-Lari-Idempotency-Key", idempotencyKey);

        try
        {
            var response = await OutboundHttp.SendAsync(_httpClient, request, _options.RequestTimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var id = response.Headers.TryGetValues("x-restli-id", out var values) ? values.FirstOrDefault() : null;
                if (id is not null && !LinkedInPostId.IsValid(id))
                {
                    return PublishFailures.OutcomeUnknown(
                        "invalid_publish_response",
                        "LinkedIn returned a post id that is not a post URN; the post may have been published. Check the account before publishing again.");
                }

                return PublishResult.Success(id ?? idempotencyKey);
            }

            // A 5xx is not retryable: LinkedIn documents no idempotency for this call, so a repeat could post twice.
            return PublishFailures.FromHttp(response.StatusCode, OutboundHttp.SafeText(response.Body, accessToken), response.Headers);
        }
        catch (OutboundHttpTimeoutException)
        {
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception) when (!OutboundHttp.IsDefinitelyNotSent(exception))
        {
            // The request may have reached LinkedIn and the post may exist: publishing again could duplicate it.
            return OutcomeUnknown();
        }
        catch (HttpRequestException exception)
        {
            // The request never left, so the post was not created and a repeat is safe.
            return PublishFailures.Transport(OutboundHttp.SafeText(exception.Message, accessToken), retryable: true);
        }
    }

    // LinkedIn answers a post with an identifier only in the response header, so a lost response leaves none to reconcile with.
    private static PublishResult OutcomeUnknown() => PublishFailures.OutcomeUnknown(
        LinkedInErrorCodes.OutcomeUnknown,
        "The LinkedIn request did not complete; the post may or may not have been published. Check the account before publishing again.");
}

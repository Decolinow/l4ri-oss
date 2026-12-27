using Lari.AI.Core.Identity.OAuthServer;
using Lari.AI.Extensions.Web.OAuthServer;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Extensions.Web.OAuthServer
{
    /// <summary>Settings of the account-linking authorization server (configuration section <see cref="SectionName"/>).</summary>
    public sealed class LariOAuthServerOptions
    {
        /// <summary>The configuration section name.</summary>
        public const string SectionName = "OAuthServer";

        /// <summary>The only scope that can be asked for.</summary>
        public const string HomeVoiceScope = "home.voice";

        /// <summary>Whether the server answers at all. Off by default: every route replies 404.</summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// The hosts a redirect URI may be saved for, compared exactly. Empty means the hosts of the Alexa account-linking redirect URLs.
        /// </summary>
        public IList<string> RedirectHosts { get; set; } = [];

        internal IReadOnlyList<string> AllowedRedirectHosts
            => RedirectHosts.Count > 0
                ? [.. RedirectHosts]
                : ["pitangui.amazon.com", "layla.amazon.com", "alexa.amazon.co.jp"];
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers the account-linking authorization server.</summary>
    public static class LariOAuthServerExtensions
    {
        /// <summary>
        /// Adds the server. It stays off until <c>OAuthServer:Enabled</c> is true. Linked devices are kept in memory unless a persistence
        /// package registers its own <see cref="IOAuthServerStore"/>. Needs the core authentication services.
        /// </summary>
        public static IServiceCollection AddLariOAuthServer(this IServiceCollection services, IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);

            services.AddOptions<LariOAuthServerOptions>().Bind(configuration.GetSection(LariOAuthServerOptions.SectionName));
            services.TryAddSingleton<IOAuthServerStore, InMemoryOAuthServerStore>();
            services.TryAddSingleton<OAuthServerService>();
            services.TryAddSingleton<IOAuthAccessTokenValidator>(provider => provider.GetRequiredService<OAuthServerService>());
            services.TryAddSingleton<OAuthRequestLimiter>();
            return services;
        }
    }
}

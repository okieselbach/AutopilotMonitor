using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>The region pair Microsoft Entra publishes for a tenant, as raw codes.</summary>
    public sealed record EntraTenantRegion(string Scope, string? SubScope)
    {
        /// <summary>
        /// The one mutation every writer applies. An answer with metadata proves Entra knows the tenant,
        /// so it also ends a "tenant not found" episode. False (declined) when the row already holds this
        /// pair and no episode is open.
        /// </summary>
        public bool ApplyTo(TenantConfiguration row)
        {
            if (string.Equals(row.TenantRegionScope, Scope, StringComparison.Ordinal)
                && string.Equals(row.TenantRegionSubScope, SubScope, StringComparison.Ordinal)
                && row.EntraTenantNotFoundSince == null)
                return false;
            row.TenantRegionScope = Scope;
            row.TenantRegionSubScope = SubScope;
            row.EntraTenantNotFoundSince = null;
            return true;
        }
    }

    /// <summary>
    /// A lookup's answer: the region; Entra's statement that it knows no such tenant
    /// (<see cref="TenantNotFound"/>, AADSTS90002); or why there is no answer. <see cref="Failure"/>
    /// carries the reason for the log in both of the latter cases.
    /// </summary>
    public sealed record EntraTenantRegionLookupResult(EntraTenantRegion? Region, string? Failure, bool TenantNotFound = false)
    {
        public static EntraTenantRegionLookupResult Found(EntraTenantRegion region) => new(region, null);

        /// <summary>An answer, not a failure to get one: Entra says the tenant does not exist.</summary>
        public static EntraTenantRegionLookupResult NotFound(string reason) => new(null, reason, TenantNotFound: true);

        public static EntraTenantRegionLookupResult Failed(string reason) => new(null, reason);
    }

    public interface IEntraTenantRegionLookup
    {
        /// <summary>
        /// Never throws: a timeout, an error status or an unusable body come back as a failure, Entra's
        /// AADSTS90002 as <see cref="EntraTenantRegionLookupResult.NotFound"/>.
        /// </summary>
        Task<EntraTenantRegionLookupResult> LookupAsync(string tenantId, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Reads a tenant's region from the sign-in metadata Microsoft Entra publishes without authentication
    /// (<c>tenant_region_scope</c> and <c>tenant_region_sub_scope</c> of the OpenID discovery document).
    /// Microsoft documents no list of values, so only the shape of a code is checked.
    /// </summary>
    public sealed class EntraTenantRegionLookup : IEntraTenantRegionLookup
    {
        private readonly IHttpClientFactory _httpClientFactory;

        public EntraTenantRegionLookup(IHttpClientFactory httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
        }

        internal static string MetadataUrl(Guid tenantId)
            => $"{Constants.EntraLoginBaseUrl}/{tenantId:D}/v2.0/.well-known/openid-configuration";

        public async Task<EntraTenantRegionLookupResult> LookupAsync(string tenantId, CancellationToken cancellationToken)
        {
            // The id lands in the URL path: anything but a GUID never leaves the process.
            if (!Guid.TryParse(tenantId, out var id))
                return EntraTenantRegionLookupResult.Failed("tenant id is no GUID");

            try
            {
                using var response = await _httpClientFactory.CreateClient()
                    .GetAsync(MetadataUrl(id), cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return ReadRefusal((int)response.StatusCode, body);

                return ReadRegion(body) is { } region
                    ? EntraTenantRegionLookupResult.Found(region)
                    : EntraTenantRegionLookupResult.Failed("the metadata carries no usable tenant_region_scope");
            }
            catch (OperationCanceledException)
            {
                return EntraTenantRegionLookupResult.Failed("timed out");
            }
            catch (JsonException)
            {
                return EntraTenantRegionLookupResult.Failed("the metadata is no readable JSON object");
            }
            catch (Exception ex)
            {
                return EntraTenantRegionLookupResult.Failed(ex.GetType().Name);
            }
        }

        /// <summary>
        /// An error status with Entra's code in the reason. Only the 400 naming AADSTS90002 (Entra's
        /// <c>invalid_tenant</c>) is the tenant-not-found answer; anything else (a 5xx, a throttle, another
        /// code) says nothing about the tenant and stays a failure.
        /// </summary>
        internal static EntraTenantRegionLookupResult ReadRefusal(int statusCode, string? body)
        {
            var refusal = EntraTokenRejection.Parse(statusCode, body);
            var reason = refusal.ErrorCode is { } code ? $"HTTP {statusCode} {code}" : $"HTTP {statusCode}";
            return statusCode == 400 && refusal.IsTenantNotFound
                ? EntraTenantRegionLookupResult.NotFound(reason)
                : EntraTenantRegionLookupResult.Failed(reason);
        }

        /// <summary>
        /// The region pair of a discovery document; null when it carries no usable scope. A sub-scope of
        /// another shape is dropped. Throws <see cref="JsonException"/> for a body that is no readable JSON
        /// object.
        /// </summary>
        internal static EntraTenantRegion? ReadRegion(string? body)
        {
            if (UpstreamJson.ParseObjectOrNull(body) is not { } root)
                return null;

            var scope = UpstreamJson.GetString(root, "tenant_region_scope");
            if (!IsCode(scope))
                return null;

            var subScope = UpstreamJson.GetString(root, "tenant_region_sub_scope");
            return new EntraTenantRegion(scope!, IsCode(subScope) ? subScope : null);
        }

        // Two to eight ASCII letters (EU, NA, WW, JPR, USGov, GCC, DODCON): the value is rendered and
        // counted, so a code of any other shape is no region.
        private static bool IsCode(string? value)
            => value is { Length: >= 2 and <= 8 } && value.All(char.IsAsciiLetter);
    }
}

using System.Text.Json;
using AutopilotMonitor.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace AutopilotMonitor.Functions.Services;

/// <summary>
/// The OpenID discovery document Microsoft Entra publishes without authentication for a tenant, addressed by
/// its id or by one of its domain names. One fetch for every reader: the host is fixed, the client follows no
/// redirect, and every way of getting no answer comes back as a reason, never as an exception.
/// </summary>
public static class EntraDiscoveryDocument
{
    internal const string HttpClientName = "entra-discovery";

    /// <summary>Registers the client of the fetch and the lookups that read the document.</summary>
    public static IServiceCollection AddEntraDiscoveryLookups(this IServiceCollection services)
    {
        // No redirects: the answer comes from the host that was asked, or it is no answer.
        services.AddHttpClient(HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IEntraTenantRegionLookup, EntraTenantRegionLookup>();
        services.AddSingleton<IEntraDomainOwnerLookup, EntraDomainOwnerLookup>();
        return services;
    }

    /// <param name="tenant">A tenant id or a DNS name. It lands in the URL path, so the caller lets nothing else through.</param>
    internal static string Url(string tenant)
        => $"{Constants.EntraLoginBaseUrl}/{tenant}/v2.0/.well-known/openid-configuration";

    /// <summary>
    /// Fetches the document and hands status and body to <paramref name="read"/>. A timeout, a transport
    /// error and a body <paramref name="read"/> cannot parse (<see cref="JsonException"/>) go to
    /// <paramref name="failed"/> with the reason.
    /// </summary>
    internal static async Task<T> ReadAsync<T>(
        IHttpClientFactory httpClientFactory, string tenant,
        Func<int, string, T> read, Func<string, T> failed, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName)
                .GetAsync(Url(tenant), cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return read((int)response.StatusCode, body);
        }
        catch (OperationCanceledException)
        {
            return failed("timed out");
        }
        catch (JsonException)
        {
            return failed("the metadata is no readable JSON object");
        }
        catch (Exception ex)
        {
            return failed(ex.GetType().Name);
        }
    }

    /// <summary>False for every status that is not the document itself, a redirect included.</summary>
    internal static bool IsDocument(int statusCode) => statusCode is >= 200 and <= 299;
}

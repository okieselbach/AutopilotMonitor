using System.Diagnostics;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;
using AutopilotMonitor.Functions.Extensions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Shared;

namespace AutopilotMonitor.Functions.Middleware;

/// <summary>
/// Emits worker-side <see cref="RequestTelemetry"/> with business context (TenantId, UserId,
/// CorrelationId, UserRole) so the Application Insights <c>requests</c> table is queryable
/// by tenant, user, and correlation ID. Runs first in the pipeline to capture accurate
/// duration including auth and policy evaluation. Non-HTTP triggers are skipped.
/// </summary>
public class RequestTelemetryMiddleware : IFunctionsWorkerMiddleware
{
    /// <summary>GC pause during the request below this is not worth a column on the row.</summary>
    internal static readonly TimeSpan GcPauseStampThreshold = TimeSpan.FromMilliseconds(100);

    private readonly TelemetryClient _telemetryClient;

    // Exact allowlist of device endpoints that READ + validate the X-Tenant-Id header (cert auth
    // for agent/*, bootstrap-token context for bootstrap/*). ONLY these may seed the requests-table
    // TenantId tag from the header. A prefix match (/api/agent/* or /api/bootstrap/*) would also
    // catch routes that never validate the header — agent/config (takes ?tenantId=),
    // agent/register-session + agent/upload-url (tenant from body), bootstrap/validate/{code},
    // bootstrap/sessions{,/{code}}, bootstrap/config, bootstrap/register-session,
    // bootstrap/upload-url (tenant from body) — where a client
    // could send X-Tenant-Id:<valid-guid> and pollute tenant attribution in telemetry.
    // Those routes get their TenantId from RequestRowMarkers.ValidatedTenantKey instead, which
    // SecurityValidator stamps only once the tenant is proven (see ResolveTenantId). The list
    // stays for the routes that never reach the validator (distress is pre-auth).
    private static readonly HashSet<string> TenantHeaderTrustedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/agent/telemetry",
        "/api/agent/error",
        "/api/agent/distress",
        "/api/bootstrap/error",
        "/api/bootstrap/telemetry",
    };

    /// <summary>
    /// Query parameters whose value is a credential: the download tickets and the e-mail updates
    /// unsubscribe token (<c>t</c>), the delegation invitation (<c>token</c>), the Azure Monitor webhook
    /// secret (<c>secret</c>). The request row keeps that one was sent, never its value: whoever reads
    /// the telemetry (a Global Admin's AI assistant through query_logs(source="telemetry") included) must not find
    /// a download, accept, unsubscribe or alert-sending capability there. A route that takes a new
    /// credential from the query adds its name here.
    /// </summary>
    internal static readonly HashSet<string> CredentialQueryParameters = new(StringComparer.OrdinalIgnoreCase) { "t", "token", "secret" };

    internal const string RedactedValue = "redacted";

    public RequestTelemetryMiddleware(TelemetryClient telemetryClient)
    {
        _telemetryClient = telemetryClient;
    }

    /// <summary>
    /// The query string as the request row records it: every value of a <see cref="CredentialQueryParameters"/>
    /// name replaced by <see cref="RedactedValue"/>, everything else as sent. Names are compared decoded, the way
    /// the function reads them.
    /// </summary>
    internal static string RedactQuery(string? queryString)
    {
        if (string.IsNullOrEmpty(queryString) || queryString == "?")
            return queryString ?? string.Empty;

        var parts = queryString.TrimStart('?').Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq < 0)
                continue;
            var name = parts[i][..eq];
            if (CredentialQueryParameters.Contains(Uri.UnescapeDataString(name.Replace('+', ' '))))
                parts[i] = $"{name}={RedactedValue}";
        }
        return "?" + string.Join("&", parts);
    }

    /// <summary>
    /// The URL of the request row: scheme, host, path and the query through <see cref="RedactQuery"/>. The query
    /// goes in escaped (<see cref="QueryString.ToUriComponent"/>), the way the row always recorded it: a raw '#'
    /// stays %23 inside its value, as the function reads it, instead of starting a fragment the redaction skips.
    /// </summary>
    internal static string RecordedUrl(HttpRequest request)
        => $"{request.Scheme}://{request.Host}{request.Path}{RedactQuery(request.QueryString.ToUriComponent())}";

    /// <summary>
    /// Tenant attribution for the request row, most trusted source first: the policy pipeline's
    /// tenant (portal / MCP routes), then the tenant <c>SecurityValidator</c> proved for an agent
    /// request (<see cref="RequestRowMarkers.ValidatedTenantKey"/> — the only source for
    /// register / config / upload-url, which validate no tenant header), and last the
    /// <c>X-Tenant-Id</c> header on the exact routes that validate it themselves
    /// (<see cref="TenantHeaderTrustedPaths"/>), when it is a well-formed GUID. Any other route
    /// gets no tenant: an anonymous caller must not be able to pollute the attribution.
    /// </summary>
    internal static string? ResolveTenantId(
        string? policyTenantId,
        IDictionary<object, object> items,
        string path,
        string? headerTenantId)
    {
        if (!string.IsNullOrEmpty(policyTenantId))
            return policyTenantId;

        if (items.TryGetValue(RequestRowMarkers.ValidatedTenantKey, out var validated)
            && validated is string validatedTenantId && !string.IsNullOrEmpty(validatedTenantId))
            return validatedTenantId;

        if (TenantHeaderTrustedPaths.Contains(path)
            && !string.IsNullOrEmpty(headerTenantId) && Guid.TryParse(headerTenantId, out _))
            return headerTenantId;

        return null;
    }

    /// <summary>
    /// The caller dimensions of the request row. A view-as request counts at the real caller — home tenant
    /// (<paramref name="tenantId"/>, resolved from <see cref="RequestContextExtensions.IdentityTenantId"/>) and
    /// Global Admin — and names the viewed tenant separately: activity, growth and usage figures read this row.
    /// </summary>
    internal static void StampCaller(IDictionary<string, string> properties, RequestContext ctx, string? tenantId)
    {
        if (!string.IsNullOrEmpty(tenantId))
            properties[RequestRowDimensions.TenantId] = tenantId;
        if (!string.IsNullOrEmpty(ctx.UserPrincipalName))
            properties[RequestRowDimensions.UserId] = ctx.UserPrincipalName;
        if (ctx.ViewAs != null)
        {
            properties[RequestRowDimensions.UserRole] = Constants.GlobalRoles.GlobalAdmin;
            properties[RequestRowDimensions.ViewAsTenantId] = ctx.TenantId;
        }
        else if (!string.IsNullOrEmpty(ctx.UserRole))
            properties[RequestRowDimensions.UserRole] = ctx.UserRole;
    }

    public async Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        var httpContext = context.GetHttpContext();
        if (httpContext == null)
        {
            // Non-HTTP trigger (timer, queue) — nothing to track
            await next(context);
            return;
        }

        var sw = Stopwatch.StartNew();
        var startTime = DateTimeOffset.UtcNow;
        var gcPauseAtStart = GC.GetTotalPauseDuration();
        Exception? caughtException = null;

        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            caughtException = ex;
            throw;
        }
        finally
        {
            sw.Stop();

            var statusCode = caughtException != null ? 500 : httpContext.Response.StatusCode;
            var functionName = context.FunctionDefinition.Name;
            var method = httpContext.Request.Method;
            var url = RecordedUrl(httpContext.Request);

            var requestTelemetry = new RequestTelemetry
            {
                Name = $"{method} {functionName}",
                Timestamp = startTime,
                Duration = sw.Elapsed,
                ResponseCode = statusCode.ToString(),
                Success = statusCode < 500,
                Url = new Uri(url),
            };

            // Distributed trace correlation
            var activity = Activity.Current;
            if (activity != null)
            {
                requestTelemetry.Context.Operation.Id = activity.RootId;
                requestTelemetry.Context.Operation.ParentId = activity.Id;
            }

            // NOTE: client_IP is deliberately NOT populated here. App Insights uses the request IP
            // only for geo-lookup and then masks the stored client_IP to 0.0.0.0 (verified: every
            // request in the resource shows 0.0.0.0), so setting Context.Location.Ip has no effect
            // on the column. On top of that, the only IP reaching the isolated worker is an Azure-
            // infra hop (West Europe), not the device's real egress IP — the device IP would need a
            // non-masked custom property AND the correct forwarded header (Front-Door-topology
            // dependent). Not worth it: TenantId (above) + CorrelationId already isolate a device.
            // See memory project_ingest_request_multiplication_429 for the full diagnosis.

            // Business context from downstream middleware
            requestTelemetry.Properties[RequestRowDimensions.Source] = RequestRowDimensions.WorkerMiddleware;
            requestTelemetry.Properties[RequestRowDimensions.FunctionName] = functionName;
            requestTelemetry.Properties[RequestRowDimensions.HttpMethod] = method;
            requestTelemetry.Properties[RequestRowDimensions.HttpPath] = httpContext.Request.Path.Value ?? "";

            var clientSource = httpContext.Request.Headers["X-Client-Source"].FirstOrDefault();
            if (!string.IsNullOrEmpty(clientSource))
                requestTelemetry.Properties[RequestRowDimensions.ClientSource] = clientSource;

            var mcpToolName = httpContext.Request.Headers["X-MCP-Tool-Name"].FirstOrDefault();
            if (!string.IsNullOrEmpty(mcpToolName))
                requestTelemetry.Properties[RequestRowDimensions.McpToolName] = mcpToolName;

            // APPLICATION PRINCIPALS — the request-row dimension that lets KQL separate automation
            // (app-only tokens) from people: "app" plus the calling client id, nothing for a person.
            if (context.GetUser() is { } principal && principal.IsApplicationPrincipal())
            {
                requestTelemetry.Properties["PrincipalKind"] = "app";
                var applicationId = principal.GetApplicationId();
                if (applicationId != null)
                    requestTelemetry.Properties["ApplicationId"] = applicationId;
            }

            // CLIENT-APP BINDING — set by ClientAppBindingMiddleware only for a delegated token a foreign
            // client application obtained: the measurement behind the enforcement switch (who would be refused).
            if (context.Items.TryGetValue(ClientAppBinding.OutcomeItemKey, out var clientBinding) && clientBinding is string clientBindingOutcome)
                requestTelemetry.Properties["ClientAppBinding"] = clientBindingOutcome;
            if (context.Items.TryGetValue(ClientAppBinding.ClientAppIdItemKey, out var clientApp) && clientApp is string clientAppId)
                requestTelemetry.Properties["ClientAppId"] = clientAppId;

            if (context.Items.TryGetValue("CorrelationId", out var corrId) && corrId is string correlationId)
                requestTelemetry.Properties[RequestRowDimensions.CorrelationId] = correlationId;

            // THROTTLE SURFACE — set by UserRateLimitMiddleware from the signed client-auth claim
            // (portal = public client, integration = confidential client / app-only). Next to the
            // self-declared ClientSource header it makes the classification auditable in KQL:
            // ClientSource == 'mcp' must always land on 'integration'.
            if (context.Items.TryGetValue(UserRateLimitMiddleware.ThrottleSurfaceItemKey, out var surface) && surface is string throttleSurface)
                requestTelemetry.Properties["ThrottleSurface"] = throttleSurface;

            // CERT-TENANT-BINDING-SHADOW — set by SecurityValidator.ObserveCertTenantBinding.
            // Carried on the request row rather than a trace line: worker-side LogInformation never
            // reaches App Insights (provider default rule is Warning+), so the bulk "Match" outcome
            // would be invisible and the shadow telemetry would have no denominator. This row already
            // exists per request and is unsampled, so the outcome costs no additional telemetry.
            if (context.Items.TryGetValue(CertTenantBinding.RequestItemKey, out var binding) && binding is string bindingOutcome)
                requestTelemetry.Properties["CertTenantBinding"] = bindingOutcome;

            // SESSION-OWNER-BINDING — set by SessionOwnerBindingObserver on register / telemetry /
            // error-report / upload-url requests. Same carrier and same reasoning as above.
            if (context.Items.TryGetValue(SessionOwnershipPolicy.RequestItemKey, out var ownerBinding) && ownerBinding is string ownerOutcome)
                requestTelemetry.Properties["SessionOwnerBinding"] = ownerOutcome;

            // DEVICE-IDENTITY-BLOCK-BINDING — set by the kill-switch call sites (telemetry / config).
            if (context.Items.TryGetValue(DeviceIdentityBinding.RequestItemKey, out var identityBinding) && identityBinding is string identityOutcome)
                requestTelemetry.Properties[DeviceIdentityBinding.RequestItemKey] = identityOutcome;

            // DEVICE-VALIDATION — the admitting validator (or None / Transient / Rejected), set by
            // SecurityValidator once the device-validation chain has run. Same carrier and reasoning.
            if (context.Items.TryGetValue(RequestRowMarkers.DeviceValidationKey, out var deviceValidation) && deviceValidation is string deviceValidationOutcome)
                requestTelemetry.Properties[RequestRowMarkers.DeviceValidationKey] = deviceValidationOutcome;

            // TLS-VERSION — set by SecurityValidator on a device call that reached the certificate
            // stage, where the platform reports the negotiated version.
            if (context.Items.TryGetValue(RequestRowMarkers.TlsVersionKey, out var tlsVersion) && tlsVersion is string tlsVersionText)
                requestTelemetry.Properties[RequestRowMarkers.TlsVersionKey] = tlsVersionText;

            // INGEST-REFUSAL — set by IngestTelemetry on its 410 paths (cascade lock vs unknown session).
            if (context.Items.TryGetValue(RequestRowMarkers.IngestRefusalKey, out var ingestRefusal) && ingestRefusal is string ingestRefusalReason)
                requestTelemetry.Properties[RequestRowMarkers.IngestRefusalKey] = ingestRefusalReason;

            // ENDPOINT-FALLBACK — set by the session registration when the agent names why it
            // registers at its fallback address.
            if (context.Items.TryGetValue(RequestRowMarkers.EndpointFallbackReasonKey, out var fallbackReason) && fallbackReason is string fallbackReasonWord)
                requestTelemetry.Properties[RequestRowMarkers.EndpointFallbackReasonKey] = fallbackReasonWord;

            // CERT-DEVICE-BINDING — the Intune device lookup behind the certificate (admitting or
            // observing), set by SecurityValidator whenever a lookup result exists for the request.
            foreach (var key in RequestRowMarkers.CertDeviceBindingKeys)
            {
                if (context.Items.TryGetValue(key, out var value) && value is string text)
                    requestTelemetry.Properties[key] = text;
            }

            // TENANT-CONFIG FRESHNESS — the stored row was read instead of this instance's cached copy
            // (a caller's own write, a refusal about to happen), or a field patch found values the
            // client believed it was changing.
            foreach (var key in RequestRowMarkers.ConfigFreshnessKeys)
            {
                if (context.Items.TryGetValue(key, out var value) && value is string text)
                    requestTelemetry.Properties[key] = text;
            }

            // SCRIPT-NAME LOOKUP — set by GetScriptDisplayNames when a lookup ran into a time limit
            // or is the portal's follow-up to one.
            if (context.Items.TryGetValue(RequestRowMarkers.ScriptNameLookupKey, out var scriptNameLookup) && scriptNameLookup is string scriptNameLookupOutcome)
                requestTelemetry.Properties[RequestRowMarkers.ScriptNameLookupKey] = scriptNameLookupOutcome;

            var reqCtx = context.GetRequestContext();
            var tenantId = ResolveTenantId(
                reqCtx.IdentityTenantId(),
                context.Items,
                httpContext.Request.Path.Value ?? string.Empty,
                httpContext.Request.Headers["X-Tenant-Id"].FirstOrDefault());
            StampCaller(requestTelemetry.Properties, reqCtx, tenantId);

            if (caughtException != null)
                requestTelemetry.Properties["ExceptionType"] = caughtException.GetType().Name;

            // Process-wide GC pause time that elapsed while this request was in flight — not the
            // request's own allocation cost. The point is the opposite: a slow request whose
            // duration is mostly GC pause was stalled by the process, not by its own work (the
            // ProcessStall event says which kind of stall). Stamped only when worth a look.
            var gcPause = GC.GetTotalPauseDuration() - gcPauseAtStart;
            if (gcPause >= GcPauseStampThreshold)
                requestTelemetry.Properties["GcPauseMs"] = Math.Round(gcPause.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Bypass the worker's adaptive sampling for this item. The SDK sampling processor
            // passes through any item whose SamplingPercentage is already set, so this is the
            // per-item opt-out that host.json "excludedTypes" (host process only) cannot provide.
            // Live-verified 2026-08-23 BEFORE this change: worker request rows carried
            // ItemCount 2-5 on weekdays (~30% of individual requests missing), so count()-based
            // queries undercounted. This copy is the single canonical request record — the host
            // duplicate is dropped by a workspace DCR transformation on AppRequests.
            ((ISupportSampling)requestTelemetry).SamplingPercentage = 100;

            try
            {
                _telemetryClient.TrackRequest(requestTelemetry);
            }
            catch
            {
                // Never let telemetry failures mask the original exception or crash the pipeline
            }
        }
    }
}

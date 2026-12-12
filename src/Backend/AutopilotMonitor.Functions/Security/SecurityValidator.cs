using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Security
{
    /// <summary>
    /// Centralized security validation for all API requests
    /// Performs certificate validation, rate limiting, and hardware whitelisting
    /// </summary>
    public class SecurityValidator
    {
        private static readonly Regex GuidRegex = new Regex(
            @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
            RegexOptions.Compiled);

        /// <summary>
        /// Validates that a string is a valid GUID format.
        /// Use this to prevent OData filter injection in Table Storage queries.
        /// </summary>
        public static bool IsValidGuid(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            return Guid.TryParse(value, out _) && GuidRegex.IsMatch(value);
        }

        /// <summary>
        /// Validates that a value is a valid GUID and throws if not.
        /// </summary>
        public static void EnsureValidGuid(string? value, string parameterName)
        {
            if (!IsValidGuid(value))
                throw new ArgumentException($"Invalid {parameterName} format. Expected a valid GUID.", parameterName);
        }

        /// <summary>
        /// Route prefix (below the host's <c>api</c> route prefix) of the token-only bootstrap
        /// endpoints. Mirrors the <c>/api/bootstrap</c> entry of the Function App's
        /// clientCertExclusionPaths: requests under it never carry a platform-verified certificate.
        /// </summary>
        public const string BootstrapRoutePrefix = "/api/bootstrap/";

        /// <summary>
        /// True when the request targets a bootstrap route (<see cref="BootstrapRoutePrefix"/>),
        /// where the bootstrap token is the sole accepted credential.
        /// </summary>
        public static bool IsBootstrapRoute(HttpRequestData req)
            => req.Url?.AbsolutePath?.StartsWith(BootstrapRoutePrefix, StringComparison.OrdinalIgnoreCase) == true;

        /// <summary>
        /// The X-Bootstrap-Token header value, or null when absent or empty. Callers must treat an
        /// empty header exactly like a missing one — header presence proves nothing.
        /// </summary>
        public static string? GetBootstrapToken(HttpRequestData req)
        {
            var value = req.Headers.Contains("X-Bootstrap-Token")
                ? req.Headers.GetValues("X-Bootstrap-Token").FirstOrDefault()
                : null;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private readonly TenantConfigurationService _configService;
        private readonly AdminConfigurationService _adminConfigService;
        private readonly RateLimitService _rateLimitService;
        private readonly AutopilotDeviceValidator _autopilotDeviceValidator;
        private readonly CorporateIdentifierValidator _corporateIdentifierValidator;
        private readonly DeviceAssociationValidator? _deviceAssociationValidator;
        private readonly CloudPcDeviceValidator? _cloudPcDeviceValidator;
        private readonly IntuneDeviceBindingValidator? _intuneDeviceBindingValidator;
        private readonly BootstrapSessionService? _bootstrapSessionService;
        private readonly IGraphAccessHealthRecorder? _accessHealth;
        private readonly ILogger _logger;

        /// <summary>
        /// What this app serves. A property, so a test validates as another app without the
        /// process-wide setting.
        /// </summary>
        internal BackendRole Role { get; init; } = BackendRoleSetting.Current;

        /// <summary>
        /// The bootstrap token as this app sees it: none on the app for devices, where the client
        /// certificate is the only credential (<see cref="BackendRoleSetting.EvaluatesBootstrapToken"/>).
        /// Every gate below reads the token through here, so a token sent there changes nothing and
        /// is never looked up.
        /// </summary>
        private string? EvaluatedBootstrapToken(HttpRequestData req)
            => Role.EvaluatesBootstrapToken() ? GetBootstrapToken(req) : null;

        public SecurityValidator(
            TenantConfigurationService configService,
            AdminConfigurationService adminConfigService,
            RateLimitService rateLimitService,
            AutopilotDeviceValidator autopilotDeviceValidator,
            CorporateIdentifierValidator corporateIdentifierValidator,
            ILogger logger,
            BootstrapSessionService? bootstrapSessionService = null,
            DeviceAssociationValidator? deviceAssociationValidator = null,
            CloudPcDeviceValidator? cloudPcDeviceValidator = null,
            IntuneDeviceBindingValidator? intuneDeviceBindingValidator = null,
            IGraphAccessHealthRecorder? accessHealth = null)
        {
            _configService = configService;
            _adminConfigService = adminConfigService;
            _rateLimitService = rateLimitService;
            _autopilotDeviceValidator = autopilotDeviceValidator;
            _corporateIdentifierValidator = corporateIdentifierValidator;
            _deviceAssociationValidator = deviceAssociationValidator;
            _cloudPcDeviceValidator = cloudPcDeviceValidator;
            _intuneDeviceBindingValidator = intuneDeviceBindingValidator;
            _bootstrapSessionService = bootstrapSessionService;
            _accessHealth = accessHealth;
            _logger = logger;
        }

        /// <summary>
        /// Resolves the effective device (agent/cert) rate limit for a tenant:
        /// the per-tenant override if set, otherwise the global default raised to the tenant
        /// edition's entitlement floor (Pro: 150/min — see FeatureEntitlementCatalog).
        /// The global AdminConfiguration read is served from a 5-minute in-memory cache.
        /// </summary>
        private async Task<int> ResolveDeviceRateLimitAsync(TenantConfiguration config)
        {
            // The global read is served from a 5-minute in-memory cache (O(1) dictionary hit on the
            // hot path), so we always take it rather than branching on the override.
            var adminConfig = await _adminConfigService.GetConfigurationAsync();
            // Edition resolves purely from the config already in hand — no extra I/O on the
            // agent hot path. Fail-closed by construction (unknown tier → Community → null floor).
            var entitlementFloor = FeatureEntitlementCatalog
                .Get(Services.TenantEntitlementService.Resolve(config, DateTime.UtcNow))
                .DeviceRateLimitPerMinute;
            return RateLimitResolver.ResolveDeviceLimit(
                config.CustomRateLimitRequestsPerMinute,
                adminConfig.GlobalRateLimitRequestsPerMinute,
                entitlementFloor);
        }

        /// <summary>
        /// Validates request security (certificate, rate limit, hardware whitelist)
        /// </summary>
        /// <param name="req">HTTP request</param>
        /// <param name="tenantId">Tenant ID for configuration lookup</param>
        /// <param name="selfReportedCloudPc">
        /// The agent's own Cloud PC verdict (<c>SessionRegistration.IsCloudPc</c>, two local W365 markers).
        /// Never an admission input: it only decides whether a Cloud PC lookup blocked by the missing
        /// add-on permission counts toward the add-on notice.
        /// </param>
        /// <returns>Security validation result</returns>
        public Task<SecurityValidationResult> ValidateRequestAsync(HttpRequestData req, string tenantId, string? sessionId = null, bool selfReportedCloudPc = false)
            => ValidateRequestAsync(req, tenantId, sessionId, selfReportedCloudPc, configConfirmed: false);

        /// <summary>
        /// Whether a gate the tenant configuration alone decides would refuse this request: the
        /// suspension, the bootstrap feature for a token request, "no validation switched on", the
        /// hardware whitelist, the confirmed Graph access loss. Mirrors those gates of the validation
        /// below in their order; pure, logs nothing. A gate added there that the configuration decides
        /// belongs here too, or it keeps refusing on an outdated copy.
        /// </summary>
        internal bool RefusesByConfiguration(TenantConfiguration config, HttpRequestData req)
        {
            if (config.IsCurrentlyDisabled())
                return true;

            // A request the bootstrap token admits is decided by the feature switch alone.
            if (EvaluatedBootstrapToken(req) != null && _bootstrapSessionService != null)
                return !Services.TenantEntitlementService.IsBootstrapEnabled(config, DateTime.UtcNow);

            if (!config.HasAnyDeviceValidation() && !config.AllowInsecureAgentRequests)
                return true;

            var hardwareAllowed = HardwareWhitelistValidator.ValidateHardware(
                req.Headers.Contains("X-Device-Manufacturer") ? req.Headers.GetValues("X-Device-Manufacturer").FirstOrDefault() : null,
                req.Headers.Contains("X-Device-Model") ? req.Headers.GetValues("X-Device-Model").FirstOrDefault() : null,
                config.GetManufacturerWhitelist(),
                config.GetModelWhitelist()).IsValid;

            return !hardwareAllowed || config.IsGraphAccessConfirmedLost();
        }

        /// <summary>
        /// Whether <paramref name="stored"/> switches on a device validation the chain did not ask
        /// while it ran on <paramref name="used"/>.
        /// </summary>
        internal static bool SwitchesOnUnaskedValidation(TenantConfiguration used, TenantConfiguration stored)
            => (stored.ValidateAutopilotDevice && !used.ValidateAutopilotDevice)
                || (stored.ValidateCorporateIdentifier && !used.ValidateCorporateIdentifier)
                || (stored.ValidateDeviceAssociation && !used.ValidateDeviceAssociation)
                || (stored.ValidateCloudPcDevice && !used.ValidateCloudPcDevice)
                || (stored.ValidateIntuneDeviceBinding && !used.ValidateIntuneDeviceBinding);

        private async Task<SecurityValidationResult> ValidateRequestAsync(
            HttpRequestData req, string tenantId, string? sessionId, bool selfReportedCloudPc, bool configConfirmed)
        {
            // The app whose platform verifies no client certificate accepts the bootstrap token only, and
            // only on the bootstrap routes; the app for devices serves no bootstrap route. The policy
            // middleware refuses both first; this is the second line, for a route catalogued in the
            // wrong tier. It runs before the tenant lookup and every credential, so the answer says
            // nothing about either.
            var onBootstrapRoute = IsBootstrapRoute(req);
            if (onBootstrapRoute ? !Role.ServesRoutesWithoutCertificate() : !Role.ServesCertificateRoutes())
            {
                _logger.LogWarning("Rejected device request: this app does not serve the route (role {Role})", Role.Name());
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.MisdirectedRequest,
                    Code = Constants.ApiErrorCodes.Forbidden,
                    ErrorMessage = onBootstrapRoute
                        ? BackendRoleSetting.NonDeviceRouteRefusedMessage
                        : BackendRoleSetting.DeviceRouteRefusedMessage
                };
            }

            // 0. Verify tenant is known and not suspended (cheapest gate — runs before cert/rate/hardware)
            var (config, tenantExists) = await _configService.TryGetConfigurationAsync(tenantId);

            if (!tenantExists)
            {
                _logger.LogWarning("Rejected agent request: unknown tenant {TenantId}", tenantId);
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Forbidden,
                    ErrorMessage = "Tenant not registered",
                    Details = "This tenant ID is not registered with the platform."
                };
            }

            // A refusal the configuration decides is never taken from a copy another instance's write
            // has outdated: the stored row is read first, before any gate has run or logged. Requests
            // the cached copy admits read nothing here. An unknown tenant needs no confirmation —
            // nothing is cached for a missing row, so that answer came from storage.
            if (!configConfirmed && RefusesByConfiguration(config, req))
            {
                configConfirmed = true;
                var stored = await _configService.ConfirmBeforeRefusalAsync(tenantId);
                if (stored != null)
                {
                    RequestRowMarkers.Stamp(req, RequestRowMarkers.ConfigConfirmKey, RefusesByConfiguration(stored, req)
                        ? RequestRowMarkers.ConfigConfirm.Confirmed
                        : RequestRowMarkers.ConfigConfirm.Averted);
                    config = stored;
                }
            }

            if (config.IsCurrentlyDisabled())
            {
                _logger.LogWarning("Rejected agent request: suspended tenant {TenantId} (reason: {Reason})",
                    tenantId, config.DisabledReason);
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Forbidden,
                    ErrorMessage = "Tenant is suspended",
                    Details = config.DisabledReason ?? "This tenant has been suspended. Contact support."
                };
            }

            // 0.5 Bootstrap token gate (pre-MDM auth for OOBE bootstrapped agents)
            // If the agent sends an X-Bootstrap-Token header, validate it and skip all other checks
            // (cert, rate limit, hardware, device validation). This enables agents started before
            // Intune enrollment to authenticate using a time-limited token generated by the admin.
            // The app for devices never takes this branch: it sees no token.
            var bootstrapTokenHeader = EvaluatedBootstrapToken(req);

            // Bootstrap routes (/api/bootstrap/*) are excluded from the platform's TLS client-cert
            // requirement so cert-less OOBE agents can reach them. That makes the token the ONLY
            // authority there: the certificate stage below must never run for these routes, because
            // on an excluded path nothing proves the caller ever completed an mTLS handshake.
            // Fail closed on a missing/empty token or a missing token service instead of falling
            // through. Derived from the request path — the same prefix the platform excludes — so
            // no function can forget to opt in.
            if (onBootstrapRoute && (bootstrapTokenHeader == null || _bootstrapSessionService == null))
            {
                if (_bootstrapSessionService == null)
                    _logger.LogError("Rejected bootstrap request for tenant {TenantId}: BootstrapSessionService is not wired", tenantId);
                else
                    _logger.LogWarning("Rejected bootstrap request for tenant {TenantId}: X-Bootstrap-Token header missing or empty", tenantId);

                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Unauthorized,
                    ErrorMessage = "X-Bootstrap-Token header is required",
                    Details = "Bootstrap endpoints authenticate with a bootstrap token only."
                };
            }

            if (!string.IsNullOrEmpty(bootstrapTokenHeader) && _bootstrapSessionService != null)
            {
                // SECURITY: Bootstrap tokens are always GUIDs. Reject non-GUID values
                // to prevent OData filter injection in the token lookup query.
                if (!IsValidGuid(bootstrapTokenHeader))
                {
                    _logger.LogWarning("Rejected agent request: bootstrap token is not a valid GUID format");
                    return new SecurityValidationResult
                    {
                        IsValid = false,
                        StatusCode = HttpStatusCode.Unauthorized,
                        ErrorMessage = "Invalid bootstrap token format",
                        Details = "Bootstrap token must be a valid GUID."
                    };
                }

                var bootstrapSession = await _bootstrapSessionService.ValidateTokenAsync(bootstrapTokenHeader);
                if (bootstrapSession == null)
                {
                    _logger.LogWarning("Rejected agent request: invalid or expired bootstrap token");
                    return new SecurityValidationResult
                    {
                        IsValid = false,
                        StatusCode = HttpStatusCode.Unauthorized,
                        ErrorMessage = "Invalid or expired bootstrap token",
                        Details = "Bootstrap token not found, expired, or revoked."
                    };
                }

                // Verify the bootstrap feature is enabled for this tenant (Pro plan or GA flag)
                if (!Services.TenantEntitlementService.IsBootstrapEnabled(config, DateTime.UtcNow))
                {
                    _logger.LogWarning("Rejected bootstrap token: feature disabled for tenant {TenantId}", tenantId);
                    return new SecurityValidationResult
                    {
                        IsValid = false,
                        StatusCode = HttpStatusCode.Forbidden,
                        ErrorMessage = "Bootstrap token feature is not enabled for this tenant"
                    };
                }

                // Verify the token's tenant matches the request tenant
                if (!string.Equals(bootstrapSession.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("Bootstrap token tenant mismatch: token={TokenTenant}, request={RequestTenant}",
                        bootstrapSession.TenantId, tenantId);
                    return new SecurityValidationResult
                    {
                        IsValid = false,
                        StatusCode = HttpStatusCode.Forbidden,
                        ErrorMessage = "Bootstrap token does not match tenant"
                    };
                }

                // Read hardware headers (informational, not enforced for bootstrap auth)
                var bsManufacturer = req.Headers.Contains("X-Device-Manufacturer")
                    ? req.Headers.GetValues("X-Device-Manufacturer").FirstOrDefault() : null;
                var bsModel = req.Headers.Contains("X-Device-Model")
                    ? req.Headers.GetValues("X-Device-Model").FirstOrDefault() : null;
                var bsSerial = req.Headers.Contains("X-Device-SerialNumber")
                    ? req.Headers.GetValues("X-Device-SerialNumber").FirstOrDefault() : null;

                _logger.LogInformation("Bootstrap token auth accepted for tenant {TenantId} (code {ShortCode})",
                    tenantId, bootstrapSession.ShortCode);

                // Rate limit check for bootstrap auth (DoS protection)
                var bsRateLimitValue = await ResolveDeviceRateLimitAsync(config);
                var bsRateLimitResult = _rateLimitService.CheckRateLimit(
                    $"bootstrap:{bootstrapTokenHeader}",
                    bsRateLimitValue
                );

                if (!bsRateLimitResult.IsAllowed)
                {
                    return new SecurityValidationResult
                    {
                        IsValid = false,
                        StatusCode = HttpStatusCode.TooManyRequests,
                        ErrorMessage = "Rate limit exceeded",
                        RateLimitResult = bsRateLimitResult
                    };
                }

                RequestRowMarkers.Stamp(req, RequestRowMarkers.ValidatedTenantKey, tenantId);
                RequestRowMarkers.Stamp(req, RequestRowMarkers.DeviceValidationKey,
                    RequestRowMarkers.DeviceValidationValue(ValidatorType.Bootstrap));
                return new SecurityValidationResult
                {
                    IsValid = true,
                    IsBootstrapAuth = true,
                    BootstrapShortCode = bootstrapSession.ShortCode,
                    Manufacturer = bsManufacturer,
                    Model = bsModel,
                    SerialNumber = bsSerial,
                    RateLimitResult = bsRateLimitResult,
                    ValidatedBy = ValidatorType.Bootstrap
                };
            }

            // Security validation is always enforced (no longer configurable per tenant)
            // Hard gate: tenant must enable at least one device validation method before agent traffic is accepted.
            // Global Admins can set AllowInsecureAgentRequests=true in the config row for test tenants.
            if (!config.HasAnyDeviceValidation() && !config.AllowInsecureAgentRequests)
            {
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Forbidden,
                    ErrorMessage = "Device validation is required",
                    Details = "Enable at least one device validation method (Autopilot, Corporate Identifier, Device Association, Windows 365 Cloud PC or Intune Enrollment) in Configuration before using the agent ingestion endpoints."
                };
            }

            // 1. Validate client certificate
            // The platform terminates mTLS (clientCertMode=Required on every non-excluded path) and
            // forwards the handshake certificate as X-ARR-ClientCert; it strips any inbound copy of
            // that header, including on excluded paths (verified 2026-08-29; measured again on
            // 2026-12-12 at the app that requires a certificate on every path, under TLS 1.3 and
            // TLS 1.2, on the first and on a later request of a connection). The TLS handshake is the
            // proof that the caller holds the private key — the certificate bytes alone are public
            // and would be replayable. That is why NO other header is ever accepted here: a
            // client-writable header decouples the certificate from key possession. Local
            // development sets X-ARR-ClientCert directly (Core Tools does not strip it).
            var certHeader = req.Headers.Contains("X-ARR-ClientCert")
                ? req.Headers.GetValues("X-ARR-ClientCert").FirstOrDefault()
                : null;

            RequestRowMarkers.StampTlsVersion(req);

            var certValidation = CertificateValidator.ValidateCertificate(certHeader, _logger);
            if (!certValidation.IsValid)
            {
                LogRequestRejection("cert", tenantId, req, sessionId,
                    extraReason: certValidation.ErrorMessage,
                    thumbprint: certValidation.Thumbprint);
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Unauthorized,
                    ErrorMessage = "Invalid or missing client certificate",
                    Details = certValidation.ErrorMessage
                };
            }

            // 1b. CERT-TENANT-BINDING — the certificate must belong to THIS tenant.
            // The chain is pinned to Microsoft's Intune roots, which every Intune tenant shares, so a
            // valid cert alone only proves "issued to some tenant". Without this gate an attacker
            // with their own Intune tenant and a known serial number of the victim tenant walks
            // straight through, because device serials are printed on the chassis.
            var certTenantOutcome = EvaluateCertTenantBinding(certValidation, tenantId, req, sessionId);
            if (CertTenantBinding.Rejects(certTenantOutcome))
            {
                LogRequestRejection("certtenant", tenantId, req, sessionId,
                    extraReason: $"certificate belongs to tenant {certValidation.CertTenantId}",
                    thumbprint: certValidation.Thumbprint);

                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Forbidden,
                    ErrorMessage = "Certificate does not belong to this tenant",
                    // Deliberately does not echo which tenant the certificate belongs to: that is
                    // the caller's own value on a genuine mismatch, and telling an attacker how the
                    // comparison landed helps them. The full pair is in the rejection log.
                    Details = "The client certificate was issued to a different Microsoft Entra tenant than this request targets."
                };
            }

            // From here on the tenant is proven (known, not suspended, certificate issued to it).
            // Register / config / upload-url take the tenant from body or query, not from a
            // validated header, so this stamp is what gives their request rows a TenantId.
            RequestRowMarkers.Stamp(req, RequestRowMarkers.ValidatedTenantKey, tenantId);

            // 2. Check rate limit (DoS protection)
            // Effective limit = per-tenant override if set, otherwise the global default.
            var rateLimitValue = await ResolveDeviceRateLimitAsync(config);

            var rateLimitResult = _rateLimitService.CheckRateLimit(
                certValidation.Thumbprint!,
                rateLimitValue
            );

            if (!rateLimitResult.IsAllowed)
            {
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.TooManyRequests,
                    ErrorMessage = "Rate limit exceeded",
                    RateLimitResult = rateLimitResult
                };
            }

            // 3. Validate hardware whitelist
            var manufacturer = req.Headers.Contains("X-Device-Manufacturer")
                ? req.Headers.GetValues("X-Device-Manufacturer").FirstOrDefault()
                : null;

            var model = req.Headers.Contains("X-Device-Model")
                ? req.Headers.GetValues("X-Device-Model").FirstOrDefault()
                : null;

            var hardwareValidation = HardwareWhitelistValidator.ValidateHardware(
                manufacturer,
                model,
                config.GetManufacturerWhitelist(),
                config.GetModelWhitelist(),
                _logger
            );

            if (!hardwareValidation.IsValid)
            {
                LogRequestRejection("hardware", tenantId, req, sessionId,
                    extraReason: hardwareValidation.ErrorMessage,
                    thumbprint: certValidation.Thumbprint);
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Forbidden,
                    ErrorMessage = "Hardware not authorized",
                    Details = hardwareValidation.ErrorMessage
                };
            }

            // 3b. CONFIRMED GRAPH ACCESS LOSS — Entra keeps refusing the tenant's app token, so every
            // validator below would fail on its token. Refused here without asking Entra: the chain
            // would spend its budget on token retries that cannot succeed. A 403 with its own code,
            // not a faster 503 (D-403): the agent ends monitoring on it, older agents stop retrying.
            // Only the maintenance recheck and a fresh portal token end the state.
            if (config.IsGraphAccessConfirmedLost())
            {
                LogRequestRejection("graphaccess", tenantId, req, sessionId,
                    extraReason: $"Graph access confirmed lost ({config.GraphAccessRejectedCode ?? "no code"})",
                    thumbprint: certValidation.Thumbprint);
                RequestRowMarkers.Stamp(req, RequestRowMarkers.DeviceValidationKey, RequestRowMarkers.DeviceValidation.AccessLost);
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Forbidden,
                    Code = Constants.ApiErrorCodes.TenantGraphAccessLost,
                    ErrorMessage = "Tenant access to Microsoft Graph is lost",
                    Details = $"Microsoft Entra keeps rejecting the app token of this tenant ({config.GraphAccessRejectedCode ?? "no code"}). "
                        + "No device can be validated until a tenant admin restores the consent in the Autopilot Monitor portal."
                };
            }

            // 4. Validate device registration (Autopilot and/or Corporate Identifier)
            string? serialNumber = req.Headers.Contains("X-Device-SerialNumber")
                ? req.Headers.GetValues("X-Device-SerialNumber").FirstOrDefault()
                : null;
            // TLS-proven device identity: the Intune managedDevice id in the certificate CN.
            TryGetIntuneDeviceIdFromCertSubject(certValidation.Subject, out var certIntuneDeviceId);
            AutopilotRegistration? autopilotRegistration = null;
            bool deviceValidated = false;
            bool deviceValidationTransient = false;
            // Largest Retry-After any transient validator asked for (GraphAuthFailure: a fresh
            // token that still lacks the permission wants 120 s, not the 30-s default).
            int? deviceValidationRetryAfter = null;
            string? deviceValidationError = null;
            ValidatorType validatedBy = ValidatorType.Unknown;
            // Switched-on validations that could not decide because their optional Graph
            // permission is missing (GraphAccessHealthRecorder turns them into tenant state).
            List<AddOnValidation>? addOnsMissingPermission = null;

            // One time budget for the whole (sequential) validator chain — see
            // DeviceValidationBudget: a stuck Graph call must not park the request past the
            // agent's own client timeout. Budget exhaustion surfaces as a transient → 503 below.
            using var validationBudget = DeviceValidationBudget.CreateChainCts();
            var validationCt = validationBudget.Token;

            if (config.ValidateAutopilotDevice)
            {
                var autopilotResult = await _autopilotDeviceValidator.ValidateAutopilotDeviceAsync(tenantId, serialNumber, sessionId, validationCt);
                if (autopilotResult.IsValid)
                {
                    deviceValidated = true;
                    autopilotRegistration = autopilotResult.Registration;
                    validatedBy = ValidatorType.AutopilotV1;
                }
                else
                {
                    deviceValidationError = autopilotResult.ErrorMessage;
                    deviceValidationTransient = autopilotResult.IsTransient;
                    deviceValidationRetryAfter = MaxRetryAfter(deviceValidationRetryAfter, autopilotResult.RetryAfterSeconds);
                }
            }

            if (!deviceValidated && config.ValidateCorporateIdentifier)
            {
                var corpResult = await _corporateIdentifierValidator.ValidateAsync(tenantId, manufacturer, model, serialNumber, sessionId, validationCt);
                if (corpResult.IsValid)
                {
                    deviceValidated = true;
                    validatedBy = ValidatorType.CorporateIdentifier;
                }
                else
                {
                    // Accumulate instead of overwrite: with several validators enabled, only the
                    // LAST failure used to surface in the 403 Details / rejection log, hiding why
                    // the earlier (usually more relevant) lookups missed. Transient is sticky-OR:
                    // if ANY validator failed transiently the device might actually be authorized,
                    // so the caller must return 503 Retry-After rather than a definitive 403.
                    deviceValidationError = CombineValidationErrors(deviceValidationError, corpResult.ErrorMessage);
                    deviceValidationTransient |= corpResult.IsTransient;
                }
            }

            // Autopilot device preparation "Device association" (GA since 2026-08-25): the device
            // was pre-associated to this tenant in Intune (Devices > Enrollment > Device association)
            // and Intune marks it corporate-owned itself — no corporate identifier upload exists for
            // it, so the two lookups above miss. Same serial-based contract and resilience as the
            // Autopilot lookup (30/5 min cache, transient → 503 below).
            if (!deviceValidated && config.ValidateDeviceAssociation && _deviceAssociationValidator != null)
            {
                var associationResult = await _deviceAssociationValidator.LookupAsync(tenantId, serialNumber, sessionId, validationCt);
                if (associationResult.IsValid)
                {
                    deviceValidated = true;
                    validatedBy = ValidatorType.DeviceAssociation;
                }
                else
                {
                    deviceValidationError = CombineValidationErrors(deviceValidationError, associationResult.ErrorMessage);
                    deviceValidationTransient |= associationResult.IsTransient;
                    deviceValidationRetryAfter = MaxRetryAfter(deviceValidationRetryAfter, associationResult.RetryAfterSeconds);
                }
            }

            // W365 fallback: Cloud PCs are structurally never Autopilot-registered, so the serial
            // lookups above always miss for them. Identity here comes from the chain-validated
            // client certificate, NOT from spoofable headers: the Subject CN carries the Intune
            // device id, and only a Windows-365-service-provisioned machine has a cloudPC object
            // with that managedDeviceId — a regular Intune-enrolled (non-Autopilot) device still
            // ends in the 403 below.
            if (!deviceValidated && config.ValidateCloudPcDevice && _cloudPcDeviceValidator != null)
            {
                var cloudPcResult = await _cloudPcDeviceValidator.ValidateCloudPcAsync(tenantId, certIntuneDeviceId, sessionId, validationCt);
                if (cloudPcResult.IsValid)
                {
                    deviceValidated = true;
                    validatedBy = ValidatorType.CloudPc;
                }
                else
                {
                    deviceValidationError = CombineValidationErrors(deviceValidationError, cloudPcResult.ErrorMessage);
                    deviceValidationTransient |= cloudPcResult.IsTransient;
                    // Every device that missed the serial lookups lands here (laptops registered in
                    // Autopilot only during enrollment, Hyper-V test VMs), and the grant admits none of
                    // them. Only a device reporting itself as a Cloud PC was kept out by the missing grant.
                    // A Cloud PC is never admitted without it, so each of its runs registers: the register
                    // request is the only one carrying the flag, and it is enough.
                    if (cloudPcResult.PermissionMissing && selfReportedCloudPc)
                        (addOnsMissingPermission ??= new List<AddOnValidation>()).Add(AddOnValidation.CloudPc);
                }
            }

            // Intune Enrollment Validation — the last accepting method and the only one that needs no
            // pre-registration: the certificate's Intune device id must resolve to a device this
            // tenant still manages. Same TLS-proven identity as the Cloud PC stage, so nothing here
            // depends on a header. Runs even when the permission was not detected, so a freshly
            // granted one is picked up through the 401/403 token refresh instead of after the
            // detector's token cache expires.
            if (!deviceValidated && config.ValidateIntuneDeviceBinding && _intuneDeviceBindingValidator != null)
            {
                var binding = await _intuneDeviceBindingValidator.ValidateAsync(
                    tenantId, certIntuneDeviceId, certValidation.NotBefore, IntuneDeviceBindingRole.Admitting, sessionId, validationCt);
                RequestRowMarkers.StampCertDeviceBinding(req, binding, IntuneDeviceBindingRole.Admitting, serialNumber);

                if (binding.IsValid)
                {
                    deviceValidated = true;
                    validatedBy = ValidatorType.IntuneEnrollment;
                }
                else
                {
                    deviceValidationError = CombineValidationErrors(deviceValidationError, binding.ErrorMessage);
                    // Transient covers a Graph outage and a device object that is not visible yet
                    // (recent certificate). A missing grant is a configuration gap, not evidence
                    // about the device, so it is answered like the missing core consent of the
                    // Autopilot and Device Association lookups (503, 120 s) rather than as
                    // "device not registered" (GraphAuthFailure).
                    if (binding.IsTransient)
                    {
                        deviceValidationTransient = true;
                    }
                    else if (binding.Outcome == IntuneDeviceBindingOutcome.PermissionMissing)
                    {
                        deviceValidationTransient = true;
                        deviceValidationRetryAfter = MaxRetryAfter(deviceValidationRetryAfter, GraphAuthFailure.PermissionMissingRetryAfterSeconds);
                        (addOnsMissingPermission ??= new List<AddOnValidation>()).Add(AddOnValidation.IntuneDeviceBinding);
                    }
                }
            }

            if (config.HasAnyDeviceValidation() && !deviceValidated)
            {
                // Only a device that stayed out counts as a consequence of the missing grant: the
                // notice must not appear while another validation admits every device.
                if (addOnsMissingPermission != null && _accessHealth != null)
                    await _accessHealth.RecordAddOnPermissionMissingAsync(tenantId, addOnsMissingPermission);

                // Transient failures (Graph API down, token issues) → 503 Retry-After so agent retries
                // Definitive failures (device not registered) → 403 Forbidden
                if (deviceValidationTransient)
                {
                    _logger.LogWarning(
                        "Device validation transient failure for tenant {TenantId}, serial {SerialNumber}. Returning 503 Retry-After.",
                        tenantId, serialNumber);

                    RequestRowMarkers.Stamp(req, RequestRowMarkers.DeviceValidationKey, RequestRowMarkers.DeviceValidation.Transient);
                    return new SecurityValidationResult
                    {
                        IsValid = false,
                        StatusCode = HttpStatusCode.ServiceUnavailable,
                        ErrorMessage = "Device validation temporarily unavailable",
                        Details = deviceValidationError,
                        RetryAfterSeconds = deviceValidationRetryAfter ?? 30
                    };
                }

                // Definitive: no switched-on validation knows the device. When the stored row switches
                // on one this pass has not asked (another instance's write), the chain runs once more
                // on it — the read above put that row into this instance's cache.
                if (!configConfirmed)
                {
                    var stored = await _configService.ConfirmBeforeRefusalAsync(tenantId);
                    if (stored != null && SwitchesOnUnaskedValidation(config, stored))
                    {
                        RequestRowMarkers.Stamp(req, RequestRowMarkers.ConfigConfirmKey, RequestRowMarkers.ConfigConfirm.Rerun);
                        return await ValidateRequestAsync(req, tenantId, sessionId, selfReportedCloudPc, configConfirmed: true);
                    }
                    if (stored != null)
                        RequestRowMarkers.Stamp(req, RequestRowMarkers.ConfigConfirmKey, RequestRowMarkers.ConfigConfirm.Confirmed);
                }

                LogRequestRejection("device", tenantId, req, sessionId,
                    extraReason: deviceValidationError,
                    thumbprint: certValidation.Thumbprint);
                RequestRowMarkers.Stamp(req, RequestRowMarkers.DeviceValidationKey, RequestRowMarkers.DeviceValidation.Rejected);
                return new SecurityValidationResult
                {
                    IsValid = false,
                    StatusCode = HttpStatusCode.Forbidden,
                    ErrorMessage = "Device not registered",
                    Details = deviceValidationError
                };
            }

            // 5. CERT-DEVICE-BINDING — observation for a device another validator admitted (or an
            // AllowInsecureAgentRequests tenant). Never admits, never rejects, and never waits for
            // Graph: the request row gets the cached outcome, and a cache miss starts a background
            // lookup — only when the tenant granted DeviceManagementManagedDevices.Read.All.
            if (validatedBy != ValidatorType.IntuneEnrollment && _intuneDeviceBindingValidator != null)
            {
                var observed = _intuneDeviceBindingValidator.TryGetCached(tenantId, certIntuneDeviceId);
                if (observed != null)
                    RequestRowMarkers.StampCertDeviceBinding(req, observed, IntuneDeviceBindingRole.Observing, serialNumber);
                else
                    _intuneDeviceBindingValidator.ObserveInBackground(tenantId, certIntuneDeviceId, certValidation.NotBefore, sessionId);
            }

            // All checks passed. The admitting validator rides on the request row: the Sessions
            // row keeps ValidatedBy per session, this is the per-request counter and timestamp.
            RequestRowMarkers.Stamp(req, RequestRowMarkers.DeviceValidationKey,
                RequestRowMarkers.DeviceValidationValue(validatedBy));
            return new SecurityValidationResult
            {
                IsValid = true,
                CertificateThumbprint = certValidation.Thumbprint,
                IntuneDeviceId = certIntuneDeviceId,
                Manufacturer = manufacturer,
                Model = model,
                SerialNumber = serialNumber,
                AutopilotRegistration = autopilotRegistration,
                RateLimitResult = rateLimitResult,
                ValidatedBy = validatedBy
            };
        }

        /// <summary>
        /// Joins the per-validator failure messages so the 403 Details / rejection log carries
        /// every miss in chain order (Autopilot | CorporateIdentifier | DeviceAssociation | CloudPc |
        /// IntuneEnrollment), not just the
        /// last validator's.
        /// </summary>
        internal static string? CombineValidationErrors(string? accumulated, string? next)
        {
            if (string.IsNullOrEmpty(next)) return accumulated;
            if (string.IsNullOrEmpty(accumulated)) return next;
            return accumulated + " | " + next;
        }

        /// <summary>Largest Retry-After requested so far (null when no validator asked for one).</summary>
        internal static int? MaxRetryAfter(int? accumulated, int? next)
            => next is int n && (accumulated is not int a || n > a) ? n : accumulated;

        /// <summary>
        /// Extracts the Intune device id from an MDM client certificate subject. Certs issued by
        /// the Microsoft Intune MDM Device CA carry the Intune managedDevice id as the CN
        /// (field-verified 2026-08-06 on a W365 Cloud PC). Returns false when the subject has no
        /// CN or the CN is not a canonical GUID — the CloudPc validator then rejects it as
        /// "not a valid Intune device id" without ever touching Graph.
        /// </summary>
        internal static bool TryGetIntuneDeviceIdFromCertSubject(string? subject, out string? intuneDeviceId)
        {
            intuneDeviceId = null;
            if (string.IsNullOrWhiteSpace(subject))
                return false;

            foreach (var part in subject!.Split(','))
            {
                var trimmed = part.Trim();
                if (!trimmed.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                    continue;

                var value = trimmed.Substring(3).Trim();
                if (IsValidGuid(value))
                {
                    intuneDeviceId = value.ToLowerInvariant();
                    return true;
                }
                return false; // first CN wins; a non-GUID CN is definitive (not an Intune MDM device cert shape)
            }

            return false;
        }

        /// <summary>
        /// CERT-TENANT-BINDING — evaluates whether the tenant stamped into the agent's certificate
        /// matches the tenant the request claims, records the outcome, and returns it so the caller
        /// can enforce. The enforcement rule itself lives in <see cref="CertTenantBinding.Rejects"/>,
        /// not here, so "what blocks a request" is answerable from one place.
        /// </summary>
        /// <remarks>
        /// Two carriers, because they answer different questions and have different costs:
        /// <list type="bullet">
        /// <item><description>Every outcome is stamped onto the request row via
        /// <see cref="CertTenantBinding.RequestItemKey"/>. That row already exists per request and is
        /// unsampled, so the denominator ("how many requests matched") costs no extra telemetry.
        /// A trace line could not do this: worker-side <c>LogInformation</c> never reaches App
        /// Insights, so the bulk "Match" case would simply be invisible.</description></item>
        /// <item><description>Outcomes that need an enforcement decision (mismatch, missing or
        /// undecodable extension) are additionally logged at Warning with the full context —
        /// thumbprint, cert tenant, session — because each one is individually actionable.</description></item>
        /// </list>
        /// </remarks>
        private string EvaluateCertTenantBinding(
            CertificateValidationResult certValidation,
            string tenantId,
            HttpRequestData req,
            string? sessionId)
        {
            var outcome = CertTenantBinding.Outcome.Match;
            try
            {
                outcome = CertTenantBinding.Evaluate(
                    certValidation.CertTenantId,
                    certValidation.CertTenantIdStatus,
                    tenantId);

                // Denominator: rides along on the request row for every outcome, including Match.
                var items = req.FunctionContext?.Items;
                if (items != null)
                    items[CertTenantBinding.RequestItemKey] = outcome;

                // Everything below is the detail record for outcomes someone has to act on.
                if (outcome == CertTenantBinding.Outcome.Match)
                    return outcome;

                var agentVersion = req.Headers.Contains("X-Agent-Version")
                    ? req.Headers.GetValues("X-Agent-Version").FirstOrDefault() ?? "n/a"
                    : "n/a";

                // Only the cert's tenant is logged, never the raw certificate. On a mismatch this is
                // the attacker-controlled side of the comparison and the single most useful field.
                const string template =
                    "AgentCertTenantBinding outcome={Outcome} enforced={Enforced} wouldReject={WouldReject} "
                    + "tenant={TenantId} certTenant={CertTenantId} status={Status} thumbprint={Thumbprint} "
                    + "session={SessionId} ver={AgentVersion}";

                var certTenant = certValidation.CertTenantId?.ToString() ?? "n/a";
                var wouldReject = CertTenantBinding.WouldRejectUnderEnforcement(outcome);

                _logger.LogWarning(template,
                    outcome, true, wouldReject, tenantId, certTenant, certValidation.CertTenantIdStatus,
                    certValidation.Thumbprint ?? "n/a", sessionId ?? "n/a", agentVersion);
            }
            catch (Exception ex)
            {
                // Fail open on our own bug. This gate exists to stop a cross-tenant certificate, and
                // an exception in the evaluation is not evidence of one - turning it into a rejection
                // would take the whole fleet down over a defect on our side.
                _logger.LogWarning(ex, "AgentCertTenantBinding evaluation failed for tenant {TenantId} - request allowed", tenantId);
                return CertTenantBinding.Outcome.Match;
            }

            return outcome;
        }

        /// <summary>
        /// Emits a structured warning with request-side context (path, hardware headers, agent
        /// version) at every fail-fast rejection point. Pairs with the cert-side warnings emitted
        /// inside <see cref="CertificateValidator"/> via shared <c>thumbprint</c> + correlates 1:1
        /// with <c>AgentDistressReport</c> events on <c>TenantId</c>+<c>SerialNumber</c>+timestamp.
        /// </summary>
        private void LogRequestRejection(string stage, string tenantId, HttpRequestData req, string? sessionId, string? extraReason, string? thumbprint)
        {
            string GetHeader(string name) => req.Headers.Contains(name)
                ? (req.Headers.GetValues(name).FirstOrDefault() ?? "n/a")
                : "n/a";

            var path = req.Url?.AbsolutePath ?? "n/a";
            var manufacturer = GetHeader("X-Device-Manufacturer");
            var model = GetHeader("X-Device-Model");
            var serial = GetHeader("X-Device-SerialNumber");
            var agentVersion = GetHeader("X-Agent-Version");

            _logger.LogWarning(
                "AgentRequestRejected stage={Stage} tenant={TenantId} path={Path} session={SessionId} thumbprint={Thumbprint} mfr={Manufacturer} model={Model} serial={SerialNumber} ver={AgentVersion} reason={Reason}",
                stage, tenantId, path, sessionId ?? "n/a", thumbprint ?? "n/a", manufacturer, model, serial, agentVersion, extraReason ?? "n/a");
        }
    }

    /// <summary>
    /// Result of security validation
    /// </summary>
    public class SecurityValidationResult
    {
        /// <summary>
        /// Whether the request passed all security checks
        /// </summary>
        public bool IsValid { get; set; }

        /// <summary>
        /// HTTP status code if validation failed
        /// </summary>
        public HttpStatusCode StatusCode { get; set; }

        /// <summary>
        /// Error message if validation failed
        /// </summary>
        public string? ErrorMessage { get; set; }

        /// <summary>
        /// Detailed error information
        /// </summary>
        public string? Details { get; set; }

        /// <summary>
        /// Certificate thumbprint (if validation succeeded)
        /// </summary>
        public string? CertificateThumbprint { get; set; }

        /// <summary>
        /// Intune device id taken from the client certificate CN (lower-case GUID). Set only on
        /// the certificate path and only when the CN has that shape. TLS-proven — the one device
        /// identifier that survives a certificate re-issue, which is why SESSION-OWNER-BINDING
        /// falls back to it when the thumbprint changed.
        /// </summary>
        public string? IntuneDeviceId { get; set; }

        /// <summary>
        /// Device manufacturer (if validation succeeded)
        /// </summary>
        public string? Manufacturer { get; set; }

        /// <summary>
        /// Device model (if validation succeeded)
        /// </summary>
        public string? Model { get; set; }

        /// <summary>
        /// Device serial number (if Autopilot device validation is enabled and succeeded)
        /// </summary>
        public string? SerialNumber { get; set; }

        /// <summary>
        /// The device's Autopilot registration as the Autopilot validator read it — set only when that
        /// validator admitted the device. Stored with the session as a server fact.
        /// </summary>
        public AutopilotRegistration? AutopilotRegistration { get; set; }

        /// <summary>
        /// Rate limit result (if validation succeeded)
        /// </summary>
        public RateLimitResult? RateLimitResult { get; set; }

        /// <summary>
        /// Suggested retry delay in seconds (set when StatusCode is 503 ServiceUnavailable)
        /// </summary>
        public int? RetryAfterSeconds { get; set; }

        /// <summary>
        /// The envelope's <c>code</c> for a refusal the agent branches on (<c>Constants.ApiErrorCodes</c>);
        /// null = the status default.
        /// </summary>
        public string? Code { get; set; }

        /// <summary>
        /// Whether this request was authenticated via a bootstrap token (pre-MDM OOBE auth)
        /// </summary>
        public bool IsBootstrapAuth { get; set; }

        /// <summary>
        /// Bootstrap session short code (only set when IsBootstrapAuth is true)
        /// </summary>
        public string? BootstrapShortCode { get; set; }

        /// <summary>
        /// Which validator ultimately authorized this device. Copied into the
        /// RegisterSession response so the agent can reconcile the enrollment-type
        /// verdict with its registry-based detection.
        /// </summary>
        public ValidatorType ValidatedBy { get; set; } = ValidatorType.Unknown;
    }
}

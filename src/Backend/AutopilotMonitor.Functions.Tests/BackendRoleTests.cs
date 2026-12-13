using System.Net;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Queueing;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// One build runs as more than one Function App; <see cref="BackendRole"/> tells an app which part
/// is its own. These tests pin what the app behind the portal (<see cref="BackendRole.Portal"/>)
/// leaves alone: the device routes a TLS client certificate authenticates (nothing in front of it
/// verifies such a handshake), the queue polling workers, timers, and the reconcile of the built-in
/// rule catalogues. What the app for devices (<see cref="BackendRole.Device"/>) leaves alone: every
/// route no client certificate authenticates except the health probe, the bootstrap token, timers
/// and the reconcile; it is the one that runs the queue polling workers. And what the app without
/// a role (<see cref="BackendRole.All"/>) keeps next to them: every route, the timers and the
/// reconcile, which makes it the control of most tests here. <see cref="BackendRole.Standalone"/>
/// is the whole backend as one app.
/// </summary>
public class BackendRoleTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string BootstrapToken = "11111111-2222-3333-4444-555555555555";

    // ── what each role answers ─────────────────────────────────────────────────────────────

    /// <summary>One row per role. A new role needs its row here and its answers in <see cref="BackendRoleSetting"/>.</summary>
    private static readonly (BackendRole Role, string Name, bool BackgroundWork, bool QueueWorkers, bool DeviceApiProbe, bool CertificateRoutes, bool OtherRoutes, bool BootstrapToken)[] RoleRows =
    {
        (BackendRole.All,        "all",        true,  false, true,  true,  true,  true),
        (BackendRole.Portal,     "portal",     false, false, false, false, true,  true),
        (BackendRole.Device,     "device",     false, true,  false, true,  false, false),
        (BackendRole.Standalone, "standalone", true,  true,  false, true,  true,  true),
    };

    public static TheoryData<BackendRole> EveryRole()
    {
        var data = new TheoryData<BackendRole>();
        foreach (var role in Enum.GetValues<BackendRole>())
            data.Add(role);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryRole))]
    public void A_role_answers_every_capability_as_its_row_says(BackendRole role)
    {
        // Runs over the enum, not over the rows: a role without a row fails here.
        var row = Assert.Single(RoleRows, r => r.Role == role);

        Assert.Equal(row.Name, role.Name());
        Assert.Equal(row.BackgroundWork, role.DoesBackgroundWork());
        Assert.Equal(row.QueueWorkers, role.RunsQueuePollingWorkers());
        Assert.Equal(row.DeviceApiProbe, role.ProbesDeviceApi());
        Assert.Equal(row.CertificateRoutes, role.ServesCertificateRoutes());
        Assert.Equal(row.OtherRoutes, role.ServesRoutesWithoutCertificate());
        Assert.Equal(row.BootstrapToken, role.EvaluatesBootstrapToken());
    }

    [Fact]
    public void A_role_without_answers_throws_instead_of_meaning_everything()
    {
        var unknown = (BackendRole)99;

        Assert.Throws<ArgumentOutOfRangeException>(() => unknown.Name());
        Assert.Throws<ArgumentOutOfRangeException>(() => unknown.ServesCertificateRoutes());
        Assert.Throws<ArgumentOutOfRangeException>(() => unknown.DoesBackgroundWork());
    }

    /// <summary>
    /// The roles of a deployment that runs as several apps. <see cref="BackendRole.Standalone"/> is
    /// the whole backend as one app and never runs next to one of them.
    /// </summary>
    private static BackendRole[] RolesThatRunSideBySide() =>
        Enum.GetValues<BackendRole>().Where(r => r != BackendRole.Standalone).ToArray();

    [Fact]
    public void Among_the_apps_that_run_side_by_side_exactly_one_does_the_background_work_and_exactly_one_runs_the_queue_polling_workers()
    {
        // Timers without a lease would run twice, and a worker deletes a message its build cannot read.
        Assert.Single(RolesThatRunSideBySide(), r => r.DoesBackgroundWork());
        Assert.Single(RolesThatRunSideBySide(), r => r.RunsQueuePollingWorkers());
    }

    [Fact]
    public void The_app_that_is_the_whole_backend_does_every_part_of_the_background_work()
    {
        // Nothing runs next to it: no other app would start a timer, drain a queue or reconcile a catalogue.
        Assert.True(BackendRole.Standalone.DoesBackgroundWork());
        Assert.True(BackendRole.Standalone.RunsQueuePollingWorkers());
    }

    [Fact]
    public void Exactly_one_role_probes_the_device_api_and_it_runs_the_timers_but_not_the_queue_polling_workers()
    {
        // The probe is a timer, so it needs an app that does the background work: anywhere else the
        // guard skips it. And it asks the other app, the one that runs the queue polling workers: the
        // probe is what starts a process there when no device reports.
        var prober = Assert.Single(Enum.GetValues<BackendRole>(), r => r.ProbesDeviceApi());

        Assert.True(prober.DoesBackgroundWork());
        Assert.False(prober.RunsQueuePollingWorkers());
    }

    // ── the setting ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_value_means_the_app_that_serves_everything(string? raw)
    {
        var role = BackendRoleSetting.Parse(raw);

        Assert.Equal(BackendRole.All, role);
        Assert.True(role.DoesBackgroundWork());
        Assert.True(role.ServesCertificateRoutes());
        Assert.Equal("all", role.Name());
    }

    [Fact]
    public void The_portal_value_selects_the_portal_role()
    {
        var role = BackendRoleSetting.Parse(BackendRoleSetting.PortalValue);

        Assert.Equal(BackendRole.Portal, role);
        Assert.False(role.DoesBackgroundWork());
        Assert.False(role.ServesCertificateRoutes());
        Assert.Equal("portal", role.Name());
    }

    [Fact]
    public void The_device_value_selects_the_device_role()
    {
        Assert.Equal(BackendRole.Device, BackendRoleSetting.Parse(BackendRoleSetting.DeviceValue));
        Assert.Equal("device", BackendRoleSetting.DeviceValue);
    }

    [Fact]
    public void The_standalone_value_selects_the_role_that_is_the_whole_backend()
    {
        Assert.Equal(BackendRole.Standalone, BackendRoleSetting.Parse(BackendRoleSetting.StandaloneValue));
        Assert.Equal("standalone", BackendRoleSetting.StandaloneValue);
    }

    [Theory]
    [InlineData("Portal")]      // exact value only: a near miss must not mean "everything"
    [InlineData("portal ")]
    [InlineData("Device")]
    [InlineData(" device")]
    [InlineData("Standalone")]
    [InlineData("standalone ")]
    [InlineData(" ")]
    [InlineData("agent")]
    [InlineData("all")]
    public void An_unknown_value_stops_the_start_and_stays_out_of_the_message(string raw)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => BackendRoleSetting.Parse(raw));

        Assert.Contains(BackendRoleSetting.EnvironmentVariable, ex.Message, StringComparison.Ordinal);
        // The message names the known values; a near miss of one of them is not told apart from that.
        var nearMiss = raw.Contains("portal", StringComparison.OrdinalIgnoreCase) || raw.Contains("device", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("standalone", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(raw) && !nearMiss)
            Assert.DoesNotContain(raw, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Program_reads_the_role_before_it_registers_anything()
    {
        var src = File.ReadAllText(TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions", "Program.cs"));

        var read = src.IndexOf("BackendRoleSetting.Current", StringComparison.Ordinal);
        var builder = src.IndexOf("FunctionsApplication.CreateBuilder", StringComparison.Ordinal);

        Assert.True(read >= 0, "Program.cs no longer reads the role: an unknown value would not stop the start");
        Assert.True(read < builder, "the role is read before the host builder exists");
    }

    // ── device routes a client certificate authenticates ────────────────────────────────────

    /// <summary>The routes the portal app answers with 421. A sixth certificate route belongs here, in the plan and in the deploy check.</summary>
    private static readonly string[] CertificateRoutes =
    {
        "POST agent/register-session",
        "POST agent/telemetry",
        "GET agent/config",
        "POST agent/upload-url",
        "POST agent/error",
    };

    [Fact]
    public void The_routes_a_certificate_authenticates_are_exactly_the_five_agent_routes()
    {
        var actual = EndpointAccessPolicyCatalog.Entries
            .Where(e => e.AuthenticatesByClientCertificate)
            .Select(e => $"{e.HttpMethod} {e.RouteTemplate}")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(CertificateRoutes.OrderBy(s => s, StringComparer.Ordinal).ToArray(), actual);
    }

    /// <summary>
    /// The routes the bootstrap token authenticates and nothing else does: what a session needs
    /// before its device has a certificate. The app for devices answers each with 421.
    /// </summary>
    private static readonly string[] BootstrapTokenRoutes =
    {
        "POST bootstrap/register-session",
        "GET bootstrap/config",
        "POST bootstrap/error",
        "POST bootstrap/telemetry",
        "POST bootstrap/upload-url",
    };

    [Fact]
    public void The_routes_a_bootstrap_token_authenticates_are_exactly_the_five_bootstrap_routes()
    {
        var actual = EndpointAccessPolicyCatalog.Entries
            .Where(e => e.Policy == EndpointPolicy.DeviceOrBootstrapAuth && !e.AuthenticatesByClientCertificate)
            .Select(e => $"{e.HttpMethod} {e.RouteTemplate}")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(BootstrapTokenRoutes.OrderBy(s => s, StringComparer.Ordinal).ToArray(), actual);
    }

    public static TheoryData<string> BootstrapTokenRoutePaths()
    {
        var data = new TheoryData<string>();
        foreach (var route in BootstrapTokenRoutes)
            data.Add("/api/" + route.Split(' ')[1]);
        return data;
    }

    [Fact]
    public void The_catalogue_and_the_validator_agree_on_what_a_bootstrap_route_is()
    {
        // Two places decide "token only": the catalogue (which routes the portal app refuses) and the
        // validator (where the certificate stage never runs). They must not drift apart.
        foreach (var entry in EndpointAccessPolicyCatalog.Entries.Where(e => e.Policy == EndpointPolicy.DeviceOrBootstrapAuth))
        {
            var request = BuildRequest($"https://example.invalid/api/{entry.RouteTemplate}");
            Assert.Equal(!SecurityValidator.IsBootstrapRoute(request), entry.AuthenticatesByClientCertificate);
        }
    }

    public static TheoryData<string, string> CertificateRouteRequests()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in CertificateRoutes)
        {
            var parts = route.Split(' ');
            data.Add(parts[0], "/api/" + parts[1]);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(CertificateRouteRequests))]
    public async Task The_portal_role_refuses_a_certificate_route_with_421(string method, string path)
    {
        var middleware = BuildMiddleware(BackendRole.Portal);

        var result = await middleware.DecideAsync(method, path, queryTenantId: null, principal: null);

        Assert.False(result.Allowed);
        Assert.Equal((int)HttpStatusCode.MisdirectedRequest, result.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.Forbidden, result.ErrorCode);
        Assert.Equal(PolicyEnforcementMiddleware.DeviceRouteOnPortalRoleReason, result.LogReason);
        Assert.Equal(EndpointPolicy.DeviceOrBootstrapAuth, result.Policy);
        Assert.False(PolicyEnforcementMiddleware.IsPrivilegedDenial(result));
    }

    [Theory]
    [MemberData(nameof(CertificateRouteRequests))]
    public async Task The_app_without_a_role_serves_the_certificate_routes(string method, string path)
    {
        var middleware = BuildMiddleware(BackendRole.All);

        var result = await middleware.DecideAsync(method, path, queryTenantId: null, principal: null);

        Assert.True(result.Allowed);
    }

    [Theory]
    [InlineData("POST", "/api/bootstrap/register-session")]
    [InlineData("GET", "/api/bootstrap/config")]
    [InlineData("POST", "/api/bootstrap/error")]
    [InlineData("POST", "/api/bootstrap/telemetry")]
    [InlineData("POST", "/api/bootstrap/upload-url")]
    [InlineData("GET", "/api/bootstrap/validate/ABC123")]
    [InlineData("POST", "/api/agent/distress")]
    [InlineData("GET", "/api/health")]
    public async Task The_portal_role_serves_the_routes_that_need_no_certificate(string method, string path)
    {
        var middleware = BuildMiddleware(BackendRole.Portal);

        var result = await middleware.DecideAsync(method, path, queryTenantId: null, principal: null);

        Assert.True(result.Allowed);
    }

    // ── the app for devices: certificate routes and the health probe, nothing else ──────────

    [Theory]
    [MemberData(nameof(CertificateRouteRequests))]
    public async Task The_device_role_serves_the_certificate_routes(string method, string path)
    {
        var middleware = BuildMiddleware(BackendRole.Device);

        var result = await middleware.DecideAsync(method, path, queryTenantId: null, principal: null);

        Assert.True(result.Allowed);
    }

    [Fact]
    public void The_health_probe_is_the_one_route_every_app_serves()
    {
        var served = EndpointAccessPolicyCatalog.Entries
            .Where(e => e.ServedByEveryApp)
            .Select(e => $"{e.HttpMethod} {e.RouteTemplate}")
            .ToArray();

        Assert.Equal(new[] { "GET health" }, served);
    }

    [Theory]
    [MemberData(nameof(EveryRole))]
    public async Task Every_role_serves_the_health_probe(BackendRole role)
    {
        var middleware = BuildMiddleware(role);

        var result = await middleware.DecideAsync("GET", "/api/health", queryTenantId: null, principal: null);

        Assert.True(result.Allowed);
    }

    [Theory]
    [InlineData("POST", "/api/bootstrap/register-session", EndpointPolicy.DeviceOrBootstrapAuth)]
    [InlineData("GET", "/api/bootstrap/config", EndpointPolicy.DeviceOrBootstrapAuth)]
    [InlineData("POST", "/api/bootstrap/error", EndpointPolicy.DeviceOrBootstrapAuth)]
    [InlineData("POST", "/api/bootstrap/telemetry", EndpointPolicy.DeviceOrBootstrapAuth)]
    [InlineData("POST", "/api/bootstrap/upload-url", EndpointPolicy.DeviceOrBootstrapAuth)]
    [InlineData("GET", "/api/bootstrap/validate/ABC123", EndpointPolicy.PublicAnonymous)]
    [InlineData("POST", "/api/agent/distress", EndpointPolicy.PublicAnonymous)]
    [InlineData("GET", "/api/stats/platform", EndpointPolicy.PublicAnonymous)]
    [InlineData("GET", "/api/health/detailed", EndpointPolicy.AuthenticatedUser)]
    public async Task The_device_role_refuses_a_route_no_certificate_authenticates_with_421(string method, string path, EndpointPolicy tier)
    {
        var middleware = BuildMiddleware(BackendRole.Device);

        // No principal: on a signed-in tier the answer would be 401 if a credential were looked at first.
        var result = await middleware.DecideAsync(method, path, queryTenantId: null, principal: null);

        Assert.False(result.Allowed);
        Assert.Equal((int)HttpStatusCode.MisdirectedRequest, result.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.Forbidden, result.ErrorCode);
        Assert.Equal(BackendRoleSetting.NonDeviceRouteRefusedMessage, result.ErrorMessage);
        Assert.Equal(PolicyEnforcementMiddleware.NonDeviceRouteOnDeviceRoleReason, result.LogReason);
        Assert.Equal(tier, result.Policy);
        Assert.False(PolicyEnforcementMiddleware.IsPrivilegedDenial(result));
    }

    [Fact]
    public async Task The_device_role_refuses_every_catalogued_route_but_the_certificate_routes_and_the_health_probe()
    {
        var middleware = BuildMiddleware(BackendRole.Device);
        var refused = 0;
        var offenders = new List<string>();

        foreach (var entry in EndpointAccessPolicyCatalog.Entries.Where(e => !e.AuthenticatesByClientCertificate && !e.ServedByEveryApp))
        {
            var path = "/api/" + Regex.Replace(entry.RouteTemplate, @"\{[^}]+\}", TenantId);
            var result = await middleware.DecideAsync(entry.HttpMethod, path, queryTenantId: null, principal: null);

            if (!result.Allowed && result.StatusCode == (int)HttpStatusCode.MisdirectedRequest
                && result.LogReason == PolicyEnforcementMiddleware.NonDeviceRouteOnDeviceRoleReason)
                refused++;
            else
                offenders.Add($"{entry.HttpMethod} {entry.RouteTemplate}: allowed={result.Allowed} status={result.StatusCode} reason={result.LogReason}");
        }

        Assert.True(offenders.Count == 0, "The device role decided a route it does not serve:\n  " + string.Join("\n  ", offenders));
        Assert.True(refused >= 300, $"the scan refused only {refused} routes; it no longer sees the catalogue");
    }

    [Theory]
    [MemberData(nameof(EveryRole))]
    public async Task The_sign_in_stage_lets_a_signed_in_route_pass_unvalidated_only_where_the_role_refuses_it(BackendRole role)
    {
        // The sign-in stage runs before the policy stage. It validates no token in two cases: the tier
        // needs none, or this app's role refuses the route and the policy stage answers 421. So a
        // refused route is answered before any sign-in is looked at, and a served signed-in route can
        // never pass unvalidated. Both stages are asked here for every route of the catalogue.
        var middleware = BuildMiddleware(role);
        var offenders = new List<string>();
        var signedIn = 0;
        var refusedSignedIn = 0;

        foreach (var entry in EndpointAccessPolicyCatalog.Entries)
        {
            var path = "/api/" + Regex.Replace(entry.RouteTemplate, @"\{[^}]+\}", TenantId);
            var needsSignIn = entry.Policy is not (EndpointPolicy.PublicAnonymous or EndpointPolicy.DeviceOrBootstrapAuth);
            var decision = await middleware.DecideAsync(entry.HttpMethod, path, queryTenantId: null, principal: null);
            var refusedByRole = !decision.Allowed && decision.StatusCode == (int)HttpStatusCode.MisdirectedRequest;
            var passesUnvalidated = AuthenticationMiddleware.SkipsJwtValidation(entry.HttpMethod, path, role);

            if (passesUnvalidated != (refusedByRole || !needsSignIn))
                offenders.Add($"{entry.HttpMethod} {entry.RouteTemplate}: passes unvalidated={passesUnvalidated}, refused by role={refusedByRole}, needs sign-in={needsSignIn}");
            // What the sign-in stage relies on should the two ever disagree.
            if (needsSignIn && decision.Allowed)
                offenders.Add($"{entry.HttpMethod} {entry.RouteTemplate}: a signed-in tier admitted a request without a principal");

            if (needsSignIn)
            {
                signedIn++;
                if (refusedByRole)
                    refusedSignedIn++;
            }
        }

        Assert.True(offenders.Count == 0, $"Sign-in stage and policy stage disagree under the role {role}:\n  " + string.Join("\n  ", offenders));
        Assert.True(signedIn >= 250, $"the scan saw only {signedIn} signed-in routes; it no longer sees the catalogue");
        Assert.Equal(role == BackendRole.Device ? signedIn : 0, refusedSignedIn);
    }

    [Fact]
    public async Task An_unregistered_route_stays_403_under_the_device_role()
    {
        var middleware = BuildMiddleware(BackendRole.Device);

        var result = await middleware.DecideAsync("GET", "/api/no-such-route", queryTenantId: null, principal: null);

        Assert.False(result.Allowed);
        Assert.Equal((int)HttpStatusCode.Forbidden, result.StatusCode);
    }

    [Theory]
    [InlineData(BootstrapToken)]
    [InlineData(null)]
    public async Task Under_the_device_role_the_validator_refuses_a_bootstrap_route(string? bootstrapToken)
    {
        // Second line, for a bootstrap route the middleware let through: no tenant lookup and no
        // token lookup happens before the refusal.
        var rig = new ValidatorRig(BackendRole.Device, acceptedBootstrapToken: BootstrapToken);
        var request = BuildRequest("https://example.invalid/api/bootstrap/config", bootstrapToken);

        var result = await rig.Validator.ValidateRequestAsync(request, TenantId);

        Assert.False(result.IsValid);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, result.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.Forbidden, result.Code);
        Assert.Equal(BackendRoleSetting.NonDeviceRouteRefusedMessage, result.ErrorMessage);
        rig.ConfigService.Verify(c => c.TryGetConfigurationAsync(It.IsAny<string>()), Times.Never);
        rig.BootstrapRepo.Verify(r => r.ValidateBootstrapTokenAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Under_the_device_role_a_valid_bootstrap_token_changes_nothing_on_a_certificate_route()
    {
        var rig = new ValidatorRig(BackendRole.Device, acceptedBootstrapToken: BootstrapToken);

        var withToken = await rig.Validator.ValidateRequestAsync(
            BuildRequest("https://example.invalid/api/agent/telemetry", BootstrapToken), TenantId);
        var withoutToken = await rig.Validator.ValidateRequestAsync(
            BuildRequest("https://example.invalid/api/agent/telemetry", bootstrapToken: null), TenantId);

        // The certificate decides both requests alike, and the token is never looked up.
        Assert.False(withToken.IsValid);
        Assert.False(withToken.IsBootstrapAuth);
        Assert.Equal(HttpStatusCode.Unauthorized, withToken.StatusCode);
        Assert.Equal("Invalid or missing client certificate", withToken.ErrorMessage);
        Assert.Equal(withoutToken.StatusCode, withToken.StatusCode);
        Assert.Equal(withoutToken.ErrorMessage, withToken.ErrorMessage);
        Assert.Equal(withoutToken.Details, withToken.Details);
        rig.BootstrapRepo.Verify(r => r.ValidateBootstrapTokenAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Without_a_role_the_same_token_admits_the_request_on_a_certificate_route()
    {
        // Control: shipped agents send the token to the certificate routes of the app without a role.
        var rig = new ValidatorRig(BackendRole.All, acceptedBootstrapToken: BootstrapToken);

        var result = await rig.Validator.ValidateRequestAsync(
            BuildRequest("https://example.invalid/api/agent/telemetry", BootstrapToken), TenantId);

        Assert.True(result.IsValid);
        Assert.True(result.IsBootstrapAuth);
        rig.BootstrapRepo.Verify(r => r.ValidateBootstrapTokenAsync(BootstrapToken), Times.Once);
    }

    [Theory]
    [InlineData(BackendRole.All, true)]
    [InlineData(BackendRole.Portal, true)]
    [InlineData(BackendRole.Standalone, true)]
    [InlineData(BackendRole.Device, false)]
    public void Only_an_app_that_looks_at_the_token_lets_it_decide_the_configuration_gate(BackendRole role, bool refusedByConfiguration)
    {
        // The tenant has no bootstrap feature. Where the token counts, the request it rides on is one
        // the configuration refuses; where it does not, the configuration admits it like any other
        // request from hardware on the whitelist.
        var rig = new ValidatorRig(role, acceptedBootstrapToken: BootstrapToken);
        var config = TenantConfiguration.CreateDefault(TenantId);
        config.AllowInsecureAgentRequests = true;
        var request = BuildRequest("https://example.invalid/api/agent/telemetry", BootstrapToken,
            ("X-Device-Manufacturer", "Microsoft Corporation"), ("X-Device-Model", "Virtual Machine"));

        Assert.Equal(refusedByConfiguration, rig.Validator.RefusesByConfiguration(config, request));
    }

    // ── the app behind the portal: the validator's second line ──────────────────────────────

    [Theory]
    [InlineData("X-ARR-ClientCert", "QUJD", null)]                                     // a certificate header anyone can send
    [InlineData(null, null, "11111111-2222-3333-4444-555555555555")]                   // a bootstrap token on a certificate route
    [InlineData(null, null, null)]
    public async Task Under_the_portal_role_the_validator_refuses_every_route_outside_bootstrap(
        string? header, string? headerValue, string? bootstrapToken)
    {
        // Second line, for a certificate route catalogued in the wrong tier: no tenant lookup, no
        // token lookup, no certificate parsing happens before the refusal.
        var rig = new ValidatorRig(BackendRole.Portal);
        var request = BuildRequest("https://example.invalid/api/agent/telemetry", bootstrapToken,
            header == null ? Array.Empty<(string, string)>() : new[] { (header, headerValue!) });

        var result = await rig.Validator.ValidateRequestAsync(request, TenantId);

        Assert.False(result.IsValid);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, result.StatusCode);
        Assert.Equal(Constants.ApiErrorCodes.Forbidden, result.Code);
        Assert.Equal(BackendRoleSetting.DeviceRouteRefusedMessage, result.ErrorMessage);
        rig.ConfigService.Verify(c => c.TryGetConfigurationAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Under_the_portal_role_the_validator_still_decides_a_bootstrap_route_by_its_token()
    {
        var rig = new ValidatorRig(BackendRole.Portal);
        var request = BuildRequest("https://example.invalid/api/bootstrap/config", bootstrapToken: null);

        var result = await rig.Validator.ValidateRequestAsync(request, TenantId);

        // Not the role's refusal: the route is served, and the missing token decides.
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Equal("X-Bootstrap-Token header is required", result.ErrorMessage);
        rig.ConfigService.Verify(c => c.TryGetConfigurationAsync(TenantId), Times.Once);
    }

    [Theory]
    [MemberData(nameof(BootstrapTokenRoutePaths))]
    public async Task Under_the_portal_role_the_token_admits_the_request_on_every_bootstrap_route(string path)
    {
        // What a session runs on before its device has a certificate.
        var rig = new ValidatorRig(BackendRole.Portal, acceptedBootstrapToken: BootstrapToken);

        var result = await rig.Validator.ValidateRequestAsync(
            BuildRequest("https://example.invalid" + path, BootstrapToken), TenantId);

        Assert.True(result.IsValid);
        Assert.True(result.IsBootstrapAuth);
        Assert.Equal("ABC123", result.BootstrapShortCode);
    }

    [Fact]
    public async Task Without_a_role_the_validator_reaches_the_certificate_stage()
    {
        var rig = new ValidatorRig(BackendRole.All);
        var request = BuildRequest("https://example.invalid/api/agent/telemetry", bootstrapToken: null);

        var result = await rig.Validator.ValidateRequestAsync(request, TenantId);

        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Equal("Invalid or missing client certificate", result.ErrorMessage);
    }

    [Fact]
    public void Every_function_that_validates_a_device_request_is_on_the_device_tier()
    {
        // The policy middleware refuses by tier. A function that validates a certificate from a route
        // on another tier would be caught by the validator alone; keep both lines in place.
        var functionsRoot = TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions", "Functions");
        var trigger = new Regex(
            @"HttpTrigger\([^)]*?""(?<method>get|post|put|patch|delete)""[^)]*?Route\s*=\s*""(?<route>[^""]+)""",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        var validating = 0;
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(functionsRoot, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            if (!source.Contains(".ValidateSecurityAsync(", StringComparison.Ordinal))
                continue;
            validating++;

            var routes = trigger.Matches(source);
            if (routes.Count == 0)
                offenders.Add($"{Path.GetFileName(file)}: validates a device request but declares no HTTP route");
            foreach (System.Text.RegularExpressions.Match route in routes)
            {
                var entry = EndpointAccessPolicyCatalog.FindPolicy(route.Groups["method"].Value, "/api/" + route.Groups["route"].Value);
                if (entry?.Policy != EndpointPolicy.DeviceOrBootstrapAuth)
                    offenders.Add($"{Path.GetFileName(file)}: {route.Groups["method"].Value.ToUpperInvariant()} {route.Groups["route"].Value} is {entry?.Policy.ToString() ?? "unregistered"}");
            }
        }

        Assert.True(validating >= 8, $"the scan found only {validating} validating functions; it no longer sees them");
        Assert.True(offenders.Count == 0,
            "A function validates a device request from a route outside the DeviceOrBootstrapAuth tier:\n  " + string.Join("\n  ", offenders));
    }

    // ── queue polling workers ───────────────────────────────────────────────────────────────

    private static Type[] QueuePollingWorkerTypes() => typeof(QueuePollingWorkerBase).Assembly.GetTypes()
        .Where(t => !t.IsAbstract && typeof(QueuePollingWorkerBase).IsAssignableFrom(t))
        .OrderBy(t => t.FullName, StringComparer.Ordinal)
        .ToArray();

    [Theory]
    [InlineData(BackendRole.Device)]
    [InlineData(BackendRole.Standalone)]
    public void The_app_for_devices_and_the_app_that_is_the_whole_backend_register_every_queue_polling_worker(BackendRole role)
    {
        var services = new ServiceCollection();

        var count = services.AddQueuePollingWorkers(role);

        var registered = services.Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType!)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(QueuePollingWorkerTypes(), registered);
        Assert.Equal(4, count);
    }

    [Theory]
    [InlineData(BackendRole.All)]
    [InlineData(BackendRole.Portal)]
    public void An_app_next_to_the_app_for_devices_registers_no_queue_polling_worker(BackendRole role)
    {
        var services = new ServiceCollection();

        var count = services.AddQueuePollingWorkers(role);

        Assert.Equal(0, count);
        Assert.Empty(services);
    }

    [Fact]
    public void Program_registers_the_queue_polling_workers_only_through_the_role()
    {
        var src = File.ReadAllText(TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions", "Program.cs"));

        Assert.Contains(".AddQueuePollingWorkers(builder.Services, backendRole)", src, StringComparison.Ordinal);
        foreach (var worker in QueuePollingWorkerTypes())
        {
            Assert.False(
                Regex.IsMatch(src, @"AddHostedService<[^>]*\b" + Regex.Escape(worker.Name) + @"\s*>", RegexOptions.Singleline),
                $"{worker.Name} is registered in Program.cs past the role; register it in AddQueuePollingWorkers");
        }
    }

    // ── timers and queue triggers ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData(BackendRole.All, false, "timerTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Run))]
    [InlineData(BackendRole.All, false, "queueTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Run))]
    [InlineData(BackendRole.All, true, "httpTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Run))]
    [InlineData(BackendRole.Portal, true, "httpTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Run))]
    [InlineData(BackendRole.Portal, false, "timerTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Skip))]
    [InlineData(BackendRole.Portal, false, "TimerTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Skip))]
    [InlineData(BackendRole.Portal, false, "queueTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.RunAndReport))]
    [InlineData(BackendRole.Portal, false, "blobTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.RunAndReport))]
    [InlineData(BackendRole.Device, true, "httpTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Run))]
    [InlineData(BackendRole.Device, false, "timerTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Skip))]
    [InlineData(BackendRole.Device, false, "queueTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.RunAndReport))]
    [InlineData(BackendRole.Standalone, false, "timerTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Run))]
    [InlineData(BackendRole.Standalone, false, "queueTrigger", nameof(BackgroundWorkGuardMiddleware.Verdict.Run))]
    public void The_guard_skips_a_timer_and_reports_a_message_trigger_in_an_app_without_background_work(
        BackendRole role, bool isHttp, string binding, string expected)
    {
        Assert.Equal(expected, BackgroundWorkGuardMiddleware.Decide(role, isHttp, new[] { binding, "table" }).ToString());
    }

    [Fact]
    public void The_guard_knows_the_binding_name_the_build_gives_a_timer()
    {
        // The guard recognises a timer by the binding type in the function metadata. The same string
        // is what the worker SDK writes for [TimerTrigger]; a rename there would turn every skip into a run.
        var attribute = typeof(Microsoft.Azure.Functions.Worker.TimerTriggerAttribute);
        var bindingName = char.ToLowerInvariant(attribute.Name[0]) + attribute.Name[1..^"Attribute".Length];

        Assert.Equal(BackgroundWorkGuardMiddleware.TimerTriggerBinding, bindingName);
    }

    [Fact]
    public void The_guard_is_the_first_middleware()
    {
        var src = File.ReadAllText(TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions", "Program.cs"));

        var guard = src.IndexOf($"UseMiddleware<{nameof(BackgroundWorkGuardMiddleware)}>()", StringComparison.Ordinal);
        var firstMiddleware = src.IndexOf("UseMiddleware<", StringComparison.Ordinal);

        Assert.True(guard >= 0, "BackgroundWorkGuardMiddleware is not registered in Program.cs");
        Assert.Equal(firstMiddleware, guard);
    }

    // ── built-in rule catalogues ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(BackendRole.Portal, false)]
    [InlineData(BackendRole.Device, false)]
    [InlineData(BackendRole.All, true)]
    [InlineData(BackendRole.Standalone, true)]
    public async Task Only_an_app_that_does_the_background_work_reconciles_the_gather_rules(BackendRole role, bool reconciles)
    {
        var embedded = BuiltInGatherRules.GetAll();
        var table = embedded.Skip(1).ToList();
        table.Add(new GatherRule
        {
            RuleId = "GATHER-OTHER-BUILD", Title = "x", Description = "x", Category = "device", CollectorType = "registry",
            Target = "HKLM\\SOFTWARE\\X", Trigger = "startup", OutputEventType = "x", Version = "1.0.0", IsBuiltIn = true, Enabled = true,
        });
        var repo = new Mock<IRuleRepository>();
        repo.Setup(r => r.GetGatherRulesAsync("global")).ReturnsAsync(table);
        repo.Setup(r => r.GetGatherRulesAsync(It.Is<string>(s => s != "global"))).ReturnsAsync(new List<GatherRule>());
        repo.Setup(r => r.GetRuleStatesAsync(It.IsAny<string>())).ReturnsAsync(new Dictionary<string, RuleState>());
        repo.Setup(r => r.StoreGatherRuleAsync(It.IsAny<GatherRule>(), It.IsAny<string>())).ReturnsAsync(true);
        repo.Setup(r => r.DeleteGatherRuleAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        repo.Setup(r => r.DeleteRuleStatesForRuleIdAcrossTenantsAsync(It.IsAny<string>())).ReturnsAsync((0, 0));
        var service = new GatherRuleService(repo.Object, NullLogger<GatherRuleService>.Instance) { Role = role };

        await service.GetAllRulesForTenantAsync(TenantId);

        AssertReconciled(repo, reconciles, missingId: embedded[0].RuleId, otherBuildId: "GATHER-OTHER-BUILD");
    }

    [Theory]
    [InlineData(BackendRole.Portal, false)]
    [InlineData(BackendRole.Device, false)]
    [InlineData(BackendRole.All, true)]
    [InlineData(BackendRole.Standalone, true)]
    public async Task Only_an_app_that_does_the_background_work_reconciles_the_analyze_rules(BackendRole role, bool reconciles)
    {
        var embedded = BuiltInAnalyzeRules.GetAll();
        var table = embedded.Skip(1).ToList();
        table.Add(new AnalyzeRule { RuleId = "ANALYZE-OTHER-BUILD", Title = "x", Version = "1.0.0", IsBuiltIn = true, Enabled = true });
        var repo = new Mock<IRuleRepository>();
        repo.Setup(r => r.GetAnalyzeRulesAsync("global")).ReturnsAsync(table);
        repo.Setup(r => r.GetAnalyzeRulesAsync(It.Is<string>(s => s != "global"))).ReturnsAsync(new List<AnalyzeRule>());
        repo.Setup(r => r.GetRuleStatesAsync(It.IsAny<string>())).ReturnsAsync(new Dictionary<string, RuleState>());
        repo.Setup(r => r.StoreAnalyzeRuleAsync(It.IsAny<AnalyzeRule>(), It.IsAny<string>())).ReturnsAsync(true);
        repo.Setup(r => r.DeleteAnalyzeRuleAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        repo.Setup(r => r.DeleteRuleStatesForRuleIdAcrossTenantsAsync(It.IsAny<string>())).ReturnsAsync((0, 0));
        var service = new AnalyzeRuleService(repo.Object, NullLogger<AnalyzeRuleService>.Instance) { Role = role };

        await service.GetAllRulesForTenantAsync(TenantId);

        AssertReconciled(repo, reconciles, missingId: embedded[0].RuleId, otherBuildId: "ANALYZE-OTHER-BUILD");
    }

    [Theory]
    [InlineData(BackendRole.Portal, false)]
    [InlineData(BackendRole.Device, false)]
    [InlineData(BackendRole.All, true)]
    [InlineData(BackendRole.Standalone, true)]
    public async Task Only_an_app_that_does_the_background_work_reconciles_the_ime_patterns(BackendRole role, bool reconciles)
    {
        var embedded = BuiltInImeLogPatterns.GetAll();
        var table = embedded.Skip(1).Select(p => p.Clone()).ToList();
        table.Add(new ImeLogPattern
        {
            PatternId = "IME-OTHER-BUILD", Category = "always", Pattern = "^x", Action = "scriptExitCode",
            Parameters = new Dictionary<string, string>(), Enabled = true, Description = "x", IsBuiltIn = true,
        });
        var repo = new Mock<IRuleRepository>();
        repo.Setup(r => r.GetImeLogPatternsAsync("global")).ReturnsAsync(() => table.Select(p => p.Clone()).ToList());
        repo.Setup(r => r.GetImeLogPatternsAsync(It.Is<string>(s => s != "global"))).ReturnsAsync(new List<ImeLogPattern>());
        repo.Setup(r => r.StoreImeLogPatternAsync(It.IsAny<ImeLogPattern>(), It.IsAny<string>())).ReturnsAsync(true);
        repo.Setup(r => r.DeleteImeLogPatternAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        var service = new ImeLogPatternService(repo.Object, NullLogger<ImeLogPatternService>.Instance) { Role = role };

        await service.GetGlobalCatalogAsync();

        AssertReconciled(repo, reconciles, missingId: embedded[0].PatternId, otherBuildId: "IME-OTHER-BUILD");
    }

    /// <summary>
    /// The table holds every embedded id but one, plus a built-in row this build does not know (another
    /// build's rule). Reconciling writes the missing id and deletes the unknown one; the portal role
    /// reads and does neither.
    /// </summary>
    private static void AssertReconciled(Mock<IRuleRepository> repo, bool reconciles, string missingId, string otherBuildId)
    {
        var writes = repo.Invocations
            .Where(i => !i.Method.Name.StartsWith("Get", StringComparison.Ordinal))
            .Select(i => i.Method.Name + "(" + string.Join(",", i.Arguments.Select(Describe)) + ")")
            .ToList();

        if (!reconciles)
        {
            Assert.True(writes.Count == 0, "an app with a role wrote to the rule tables:\n  " + string.Join("\n  ", writes));
            return;
        }
        Assert.Contains(writes, w => w.StartsWith("Store", StringComparison.Ordinal) && w.Contains(missingId, StringComparison.Ordinal));
        Assert.Contains(writes, w => w.StartsWith("Delete", StringComparison.Ordinal) && w.Contains(otherBuildId, StringComparison.Ordinal));
    }

    private static string Describe(object? argument) => argument switch
    {
        GatherRule g => g.RuleId,
        AnalyzeRule a => a.RuleId,
        ImeLogPattern p => p.PatternId,
        _ => argument?.ToString() ?? "null",
    };

    // ── harness ─────────────────────────────────────────────────────────────────────────────

    private static PolicyEnforcementMiddleware BuildMiddleware(BackendRole role)
    {
        var repo = new Mock<IAdminRepository>();
        var configRepo = new Mock<IConfigRepository>();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var bindings = new AdminIdentityBindingService(repo.Object, cache, NullLogger<AdminIdentityBindingService>.Instance);
        var globalAdmin = new GlobalAdminService(repo.Object, bindings, cache, NullLogger<GlobalAdminService>.Instance);
        var delegatedAdmin = new DelegatedAdminService(
            repo.Object, bindings, new StubTenantEntitlementService(TenantEdition.Pro), cache,
            NullLogger<DelegatedAdminService>.Instance);
        var tenantAdmins = new TenantAdminsService(repo.Object, cache, NullLogger<TenantAdminsService>.Instance);
        var tenantConfig = new TenantConfigurationService(configRepo.Object, NullLogger<TenantConfigurationService>.Instance, cache);

        return new PolicyEnforcementMiddleware(
            NullLogger<PolicyEnforcementMiddleware>.Instance, globalAdmin, delegatedAdmin, bindings,
            new TenantMemberRoleResolver(tenantAdmins, tenantConfig), tenantConfig, new RecordingDenialReporter())
        {
            Role = role,
        };
    }

    private sealed class ValidatorRig
    {
        public Mock<TenantConfigurationService> ConfigService { get; }
        public Mock<IBootstrapRepository> BootstrapRepo { get; } = new();
        public SecurityValidator Validator { get; }

        /// <summary>
        /// <paramref name="acceptedBootstrapToken"/> wires the token service and a tenant that has the
        /// bootstrap feature: storage knows that one token. Without it the validator has no token service.
        /// </summary>
        public ValidatorRig(BackendRole role, string? acceptedBootstrapToken = null)
        {
            var configRepo = Mock.Of<IConfigRepository>();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var config = TenantConfiguration.CreateDefault(TenantId);
            config.AllowInsecureAgentRequests = true;
            config.BootstrapTokenEnabled = acceptedBootstrapToken != null;

            BootstrapSessionService? bootstrapSessions = null;
            if (acceptedBootstrapToken != null)
            {
                BootstrapRepo.Setup(r => r.ValidateBootstrapTokenAsync(acceptedBootstrapToken)).ReturnsAsync(new BootstrapSession
                {
                    TenantId = TenantId,
                    ShortCode = "ABC123",
                    Token = acceptedBootstrapToken,
                    CreatedAt = DateTime.UtcNow.AddHours(-1),
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                    CreatedByUpn = "admin@contoso.example",
                    Label = "",
                });
                bootstrapSessions = new BootstrapSessionService(
                    BootstrapRepo.Object, NullLogger<BootstrapSessionService>.Instance, new MemoryCache(new MemoryCacheOptions()));
            }

            ConfigService = new Mock<TenantConfigurationService>(configRepo, Mock.Of<ILogger<TenantConfigurationService>>(), cache) { CallBase = false };
            ConfigService.Setup(x => x.TryGetConfigurationAsync(It.IsAny<string>())).ReturnsAsync((config, true));
            var adminConfig = new Mock<AdminConfigurationService>(configRepo, Mock.Of<ILogger<AdminConfigurationService>>(), cache) { CallBase = false };
            adminConfig.Setup(x => x.GetConfigurationAsync()).ReturnsAsync(new AdminConfiguration());

            Validator = new SecurityValidator(
                configService: ConfigService.Object,
                adminConfigService: adminConfig.Object,
                rateLimitService: new RateLimitService(cache, Mock.Of<ILogger<RateLimitService>>()),
                autopilotDeviceValidator: null!,
                corporateIdentifierValidator: null!,
                logger: NullLogger.Instance,
                bootstrapSessionService: bootstrapSessions)
            {
                Role = role,
            };
        }
    }

    private static HttpRequestData BuildRequest(string url, string? bootstrapToken = null, params (string Name, string Value)[] headers)
    {
        var context = new Mock<Microsoft.Azure.Functions.Worker.FunctionContext>();
        context.SetupGet(c => c.Items).Returns(new Dictionary<object, object>());
        var request = new Mock<HttpRequestData>(context.Object);

        var collection = new HttpHeadersCollection();
        if (bootstrapToken != null)
            collection.Add("X-Bootstrap-Token", bootstrapToken);
        foreach (var (name, value) in headers)
            collection.Add(name, value);

        request.SetupGet(r => r.Headers).Returns(collection);
        request.SetupGet(r => r.Url).Returns(new Uri(url));
        // Query is virtual: without CallBase a loose mock answers null instead of parsing Url.
        request.SetupGet(r => r.Query).CallBase();
        return request.Object;
    }
}

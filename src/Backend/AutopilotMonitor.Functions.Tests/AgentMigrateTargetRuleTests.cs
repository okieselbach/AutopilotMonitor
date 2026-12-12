using AutopilotMonitor.Functions.Functions.Config;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.Caching;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// One build answers the agent's config request at more than one app. The configured migration
/// target leaves with an answer only where the agent can follow it: to a device its client
/// certificate authenticated, and never when it names the app that is answering. What the resolver
/// derives stays untouched (<see cref="AgentConfigResolverTests"/>): the portal's report reads it.
/// </summary>
public class AgentMigrateTargetRuleTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string TargetHost = "app-devices.azurewebsites.net";
    private const string Target = "https://" + TargetHost;
    private const string OtherAppHost = "app-main.azurewebsites.net";

    private static readonly Uri RequestAtOtherApp = new($"https://{OtherAppHost}/api/agent/config?tenantId={TenantId}");
    private static readonly Uri RequestAtTarget = new($"https://{TargetHost}/api/agent/config?tenantId={TenantId}");
    private static readonly Uri RequestAtCustomDomain = new($"https://devices.example.net/api/agent/config?tenantId={TenantId}");

    private static SecurityValidationResult CertificateCaller() => new() { IsValid = true };
    private static SecurityValidationResult BootstrapCaller() => new() { IsValid = true, IsBootstrapAuth = true };

    // ── the rule ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_certificate_caller_gets_the_target_that_names_another_app()
    {
        Assert.True(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), Target, RequestAtOtherApp, OtherAppHost));
    }

    [Fact]
    public void A_bootstrap_caller_never_gets_a_target()
    {
        Assert.False(GetAgentConfigFunction.MayServeMigrateTarget(BootstrapCaller(), Target, RequestAtOtherApp, OtherAppHost));
    }

    [Fact]
    public void A_target_that_names_the_address_the_caller_used_stays_in()
    {
        Assert.False(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), Target, RequestAtTarget, appHostName: null));
    }

    [Theory]
    [InlineData(TargetHost)]
    [InlineData("APP-DEVICES.AZUREWEBSITES.NET")]
    public void A_target_that_names_the_answering_app_stays_in_under_a_custom_domain(string appHostName)
    {
        // The caller used the custom domain; the target is the same app under its default host name.
        Assert.False(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), Target, RequestAtCustomDomain, appHostName));
    }

    [Fact]
    public void A_target_in_other_letter_case_still_names_the_address_the_caller_used()
    {
        Assert.False(GetAgentConfigFunction.MayServeMigrateTarget(
            CertificateCaller(), "https://APP-DEVICES.azurewebsites.net", RequestAtTarget, appHostName: null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_an_app_host_name_the_address_the_caller_used_decides_alone(string? appHostName)
    {
        Assert.True(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), Target, RequestAtOtherApp, appHostName));
        Assert.False(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), Target, RequestAtTarget, appHostName));
    }

    [Fact]
    public void Without_a_request_address_the_app_host_name_decides_alone()
    {
        Assert.True(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), Target, requestUrl: null, OtherAppHost));
        Assert.False(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), Target, requestUrl: null, TargetHost));
    }

    [Theory]
    [InlineData("app-devices.azurewebsites.net")]   // no scheme
    [InlineData("/api")]
    [InlineData("")]
    public void A_target_that_is_no_absolute_address_is_withheld(string target)
    {
        Assert.False(GetAgentConfigFunction.MayServeMigrateTarget(CertificateCaller(), target, RequestAtOtherApp, OtherAppHost));
    }

    // ── what leaves with the answer, and the evidence for it ────────────────────────────────

    [Fact]
    public void A_served_target_stays_in_the_answer_and_is_logged_as_served()
    {
        var resolution = Resolution(Target);
        var logger = new CapturingLogger<GetAgentConfigFunction>();

        GetAgentConfigFunction.SettleMigrateTarget(
            resolution, CertificateCaller(), RequestAtOtherApp, OtherAppHost, logger, TenantId, "SERIAL-1", "2.0.1513");

        Assert.Equal(Target, resolution.Response.MigrateToApiBaseUrl);
        var line = Assert.Single(logger.Warnings);
        Assert.StartsWith("AgentMigrateServed:", line, StringComparison.Ordinal);
        Assert.Contains($"tenant={TenantId}", line, StringComparison.Ordinal);
        Assert.Contains("serial=SERIAL-1", line, StringComparison.Ordinal);
        Assert.Contains("agentVersion=2.0.1513", line, StringComparison.Ordinal);
        Assert.Contains($"target={Target}", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_target_withheld_from_a_bootstrap_caller_leaves_the_answer_and_writes_no_evidence()
    {
        var resolution = Resolution(Target);
        var logger = new CapturingLogger<GetAgentConfigFunction>();

        GetAgentConfigFunction.SettleMigrateTarget(
            resolution, BootstrapCaller(), RequestAtOtherApp, OtherAppHost, logger, TenantId, "SERIAL-1", "2.0.1513");

        // "Served" is delivery evidence: a line for a target that did not leave would count a move that never happens.
        Assert.Null(resolution.Response.MigrateToApiBaseUrl);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void A_target_that_names_the_answering_app_leaves_the_answer_and_writes_no_evidence()
    {
        var resolution = Resolution(Target);
        var logger = new CapturingLogger<GetAgentConfigFunction>();

        GetAgentConfigFunction.SettleMigrateTarget(
            resolution, CertificateCaller(), RequestAtCustomDomain, TargetHost, logger, TenantId, "SERIAL-1", "2.0.1513");

        Assert.Null(resolution.Response.MigrateToApiBaseUrl);
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_configured_target_that_failed_validation_is_still_reported(bool bootstrapCaller)
    {
        var resolution = Resolution(target: null, rejectedCandidate: "https://evil.example");
        var logger = new CapturingLogger<GetAgentConfigFunction>();

        GetAgentConfigFunction.SettleMigrateTarget(
            resolution, bootstrapCaller ? BootstrapCaller() : CertificateCaller(), RequestAtOtherApp, OtherAppHost,
            logger, TenantId, "SERIAL-1", "2.0.1513");

        Assert.Null(resolution.Response.MigrateToApiBaseUrl);
        var line = Assert.Single(logger.Warnings);
        Assert.StartsWith("AgentMigrateRejected:", line, StringComparison.Ordinal);
        Assert.Contains("candidate=https://evil.example", line, StringComparison.Ordinal);
    }

    [Fact]
    public void An_answer_without_a_target_writes_nothing()
    {
        var resolution = Resolution(target: null);
        var logger = new CapturingLogger<GetAgentConfigFunction>();

        GetAgentConfigFunction.SettleMigrateTarget(
            resolution, CertificateCaller(), RequestAtOtherApp, OtherAppHost, logger, TenantId, "SERIAL-1", "2.0.1513");

        Assert.Null(resolution.Response.MigrateToApiBaseUrl);
        Assert.Empty(logger.Entries);
    }

    private static AgentConfigResolution Resolution(string? target, string? rejectedCandidate = null)
        => new(new AgentConfigResponse { MigrateToApiBaseUrl = target }, rejectedCandidate);
}

using System.Security.Cryptography.X509Certificates;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The shipped rule ANALYZE-NET-006 on a blocked upload, driven through the real RuleEngine with
/// the embedded rule JSON. Its condition names the organizations of the backend's own certificate
/// issuers as text, beside the list the tenant notice and the bell judge by
/// (<see cref="ServerCertificateIssuer.BackendOrganizations"/>). Both have to name the same ones,
/// or a session and the notice disagree about the same device.
/// </summary>
public class TlsInspectionRuleTests
{
    private const string RuleId = "ANALYZE-NET-006";
    private const string TenantId = "a1b2c3d4-e5f6-7890-abcd-ef1234567890";
    private const string SessionId = "b2c3d4e5-f6a7-8901-bcde-f12345678901";

    [Fact]
    public async Task Fires_ForAnIssuerThatIsNoneOfTheBackendsOwn()
    {
        var outcome = await RunAsync(UploadBlocked("CN=Example Inspection CA, O=Example Security Ltd, C=US"));

        Assert.Contains(outcome.Results, r => r.RuleId == RuleId);
    }

    public static TheoryData<string> BackendOrganizations()
    {
        var data = new TheoryData<string>();
        foreach (var organization in ServerCertificateIssuer.BackendOrganizations) data.Add(organization);
        return data;
    }

    [Theory]
    [MemberData(nameof(BackendOrganizations))]
    public async Task Silent_ForEveryOrganizationOfTheBackendsOwnIssuers(string organization)
    {
        var outcome = await RunAsync(UploadBlocked(IssuerOf(organization)));

        Assert.DoesNotContain(outcome.Results, r => r.RuleId == RuleId);
    }

    [Fact]
    public async Task Silent_WhenTheAgentDidNotKnowTheIssuer()
    {
        var outcome = await RunAsync(UploadBlocked(string.Empty));

        Assert.DoesNotContain(outcome.Results, r => r.RuleId == RuleId);
    }

    [Fact]
    public void Condition_NamesNoOrganizationBeyondTheList()
    {
        var condition = Assert.Single(Rule().Conditions);

        // "^$" for an issuer the agent did not know, then one alternative per organization.
        Assert.Equal(ServerCertificateIssuer.BackendOrganizations.Count + 1, condition.Value.Split('|').Length);
    }

    // ===== Helpers =====

    private static AnalyzeRule Rule()
    {
        var rule = BuiltInAnalyzeRules.GetAll().FirstOrDefault(r => r.RuleId == RuleId);
        Assert.NotNull(rule);
        return rule!;
    }

    /// <summary>An issuer of that organization as .NET writes a distinguished name: it quotes a value that carries a comma.</summary>
    private static string IssuerOf(string organization)
    {
        var name = new X500DistinguishedNameBuilder();
        name.AddCommonName("Example Issuing CA");
        name.AddOrganizationName(organization);
        name.AddCountryOrRegion("US");
        return name.Build().Name;
    }

    /// <summary>The event with the data keys the agent writes for an intercepted upload.</summary>
    private static EnrollmentEvent UploadBlocked(string serverCertIssuer) => new()
    {
        EventId = Guid.NewGuid().ToString(),
        TenantId = TenantId,
        SessionId = SessionId,
        EventType = Constants.EventTypes.TelemetryUploadBlocked,
        Source = "TelemetryUploadOrchestrator",
        Severity = EventSeverity.Warning,
        Timestamp = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc),
        Sequence = 10,
        Data = new Dictionary<string, object>
        {
            ["reason"] = "client_certificate_required",
            ["operation"] = "agent/telemetry",
            ["statusCode"] = 403,
            ["pageTitle"] = "Web App - Unavailable",
            ["serverHost"] = "agent.autopilotmonitor.com",
            ["serverCertIssuer"] = serverCertIssuer,
            ["firstBlockedAtUtc"] = "2026-12-13T11:59:30.0000000Z",
        },
    };

    private static async Task<AnalysisOutcome> RunAsync(EnrollmentEvent uploadBlocked)
    {
        var ruleRepo = new Mock<IRuleRepository>();
        ruleRepo.Setup(r => r.GetAnalyzeRulesAsync("global")).ReturnsAsync(new List<AnalyzeRule> { Rule() });
        ruleRepo.Setup(r => r.GetAnalyzeRulesAsync(TenantId)).ReturnsAsync(new List<AnalyzeRule>());
        ruleRepo.Setup(r => r.GetRuleStatesAsync(It.IsAny<string>())).ReturnsAsync(new Dictionary<string, RuleState>());
        ruleRepo.Setup(r => r.GetRuleResultsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(new List<RuleResult>());

        var sessionRepo = new Mock<ISessionRepository>();
        sessionRepo.Setup(s => s.GetSessionEventsStrictAsync(TenantId, SessionId, It.IsAny<int>()))
            .ReturnsAsync(new List<EnrollmentEvent> { uploadBlocked });

        var ruleService = new AnalyzeRuleService(ruleRepo.Object, NullLogger<AnalyzeRuleService>.Instance);
        var engine = new RuleEngine(ruleService, ruleRepo.Object, sessionRepo.Object, NullLogger<TlsInspectionRuleTests>.Instance);

        return await engine.AnalyzeSessionAsync(TenantId, SessionId);
    }
}

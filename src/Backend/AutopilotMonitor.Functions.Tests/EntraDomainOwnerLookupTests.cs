using System.Net;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.GraphResolution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Which tenant a sign-in name belongs to is Microsoft Entra's answer for the name's domain. The lookup has
/// three outcomes and binds on one of them only; everything it cannot read is "no answer", never a tenant.
/// </summary>
public class EntraDomainOwnerLookupTests
{
    private const string TenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
    private const string Upn = "jane@partner.example";
    private const string Discovery = "/.well-known/openid-configuration";

    private static string Document(string issuer) =>
        "{\"token_endpoint\":\"https://login.microsoftonline.com/" + TenantId + "/oauth2/v2.0/token\",\"issuer\":\"" + issuer
        + "\",\"tenant_region_scope\":\"EU\",\"cloud_instance_name\":\"microsoftonline.com\"}";

    private static readonly string TenantDocument = Document($"https://login.microsoftonline.com/{TenantId}/v2.0");

    private static (EntraDomainOwnerLookup Sut, StubHttpMessageHandler Http) Build(HttpStatusCode status, string body)
    {
        var http = new StubHttpMessageHandler().When(Discovery, status, body);
        return (new EntraDomainOwnerLookup(new StubHttpClientFactory(http), NullLogger<EntraDomainOwnerLookup>.Instance), http);
    }

    // ---- Tenant ------------------------------------------------------------------------------

    [Fact]
    public async Task Asks_Entra_for_the_domain_of_the_name_and_reads_the_tenant_from_the_issuer()
    {
        var (sut, http) = Build(HttpStatusCode.OK, TenantDocument);

        var owner = await sut.LookupAsync("Jane@Partner.Example");

        Assert.Equal(EntraDomainOwner.Of(Guid.Parse(TenantId)), owner);
        Assert.Equal(TenantId, owner.TenantId);
        Assert.Equal("https://login.microsoftonline.com/partner.example/v2.0/.well-known/openid-configuration", Assert.Single(http.Requests));
    }

    public static TheoryData<string> LongestNamesThatAreStillDnsNames() => new()
    {
        "jane@" + new string('a', 63) + ".example",
        // 253 characters: three labels of 63, one of 61, three dots.
        "jane@" + string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61)),
        "jane@sub-1.partner.example",
        "jane@xn--prtner-bua.example",
    };

    [Theory]
    [MemberData(nameof(LongestNamesThatAreStillDnsNames))]
    public async Task A_DNS_name_at_the_length_limits_is_asked(string upn)
    {
        var (sut, http) = Build(HttpStatusCode.OK, TenantDocument);

        var owner = await sut.LookupAsync(upn);

        Assert.True(owner.Names(TenantId));
        Assert.Single(http.Requests);
    }

    // ---- Only a DNS name leaves the process -----------------------------------------------------

    public static TheoryData<string?> NamesWithoutADnsDomain() => new()
    {
        null,
        "",
        "jane",
        "jane@",
        "@partner.example",
        "jane@a@partner.example",
        "jane@@partner.example",
        // The tenant segments Entra answers for every caller, and a bare tenant id.
        "jane@common",
        "jane@organizations",
        "jane@consumers",
        "jane@" + TenantId,
        "app:" + TenantId,
        // Everything that would change the request path or host.
        "jane@partner.example/../common",
        "jane@partner.example/common",
        "jane@partner.example?x=1",
        "jane@partner.example#x",
        "jane@partner.example:443",
        "jane@partner%2eexample.net",
        "jane@partner.example\\common",
        "jane@partner .example",
        "jane@partner.example\n",
        "jane@pärtner.example",
        "jane@partner_one.example",
        // Empty labels.
        "jane@.partner.example",
        "jane@partner..example",
        "jane@partner.example.",
        // One over each length limit.
        "jane@" + new string('a', 64) + ".example",
        "jane@" + string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 62)),
    };

    [Theory]
    [MemberData(nameof(NamesWithoutADnsDomain))]
    public async Task A_name_without_a_DNS_domain_has_no_tenant_and_never_leaves_the_process(string? upn)
    {
        var (sut, http) = Build(HttpStatusCode.OK, TenantDocument);

        var owner = await sut.LookupAsync(upn);

        Assert.Equal(EntraDomainOwnerAnswer.NoTenant, owner.Answer);
        Assert.Null(owner.TenantId);
        Assert.Empty(http.Requests);
    }

    // ---- A bare domain -------------------------------------------------------------------------

    [Fact]
    public async Task A_bare_domain_is_asked_as_it_is()
    {
        var (sut, http) = Build(HttpStatusCode.OK, TenantDocument);

        var owner = await sut.LookupDomainAsync("Partner.Example");

        Assert.True(owner.Names(TenantId));
        Assert.Equal("https://login.microsoftonline.com/partner.example/v2.0/.well-known/openid-configuration", Assert.Single(http.Requests));
    }

    public static TheoryData<string?> DomainsThatAreNoDnsName() => new()
    {
        null,
        "",
        "common",
        "organizations",
        "consumers",
        TenantId,
        // A sign-in name is no domain.
        Upn,
        "partner.example/../common",
        "partner.example?x=1",
        "partner.example:443",
        "partner.example\\common",
        "pärtner.example",
        "partner..example",
        "partner.example.",
        new string('a', 64) + ".example",
    };

    [Theory]
    [MemberData(nameof(DomainsThatAreNoDnsName))]
    public async Task A_bare_domain_that_is_no_DNS_name_has_no_tenant_and_never_leaves_the_process(string? domain)
    {
        var (sut, http) = Build(HttpStatusCode.OK, TenantDocument);

        var owner = await sut.LookupDomainAsync(domain);

        Assert.Equal(EntraDomainOwnerAnswer.NoTenant, owner.Answer);
        Assert.Empty(http.Requests);
    }

    // ---- No tenant -----------------------------------------------------------------------------

    // The shape Entra sends for a domain no tenant has verified (ids replaced).
    private const string DomainNotFoundBody =
        "{\"error\":\"invalid_tenant\",\"error_description\":\"AADSTS90002: Tenant 'partner.example' not found. Check to make sure"
        + " you have the correct tenant ID and are signing into the correct cloud. Trace ID: 00000000-0000-0000-0000-000000000001\","
        + "\"error_codes\":[90002],\"timestamp\":\"2026-12-04 16:36:38Z\",\"error_uri\":\"https://login.microsoftonline.com/error?code=90002\"}";

    [Theory]
    [InlineData(DomainNotFoundBody, "HTTP 400 AADSTS90002")]
    [InlineData("{\"error\":\"invalid_tenant\",\"error_description\":\"AADSTS90002: Tenant not found.\"}", "HTTP 400 AADSTS90002")]
    [InlineData("{\"error\":\"invalid_request\",\"error_codes\":[900023]}", "HTTP 400 AADSTS900023")]
    public async Task Entra_knowing_no_tenant_for_the_domain_is_an_answer(string body, string reason)
    {
        var (sut, _) = Build(HttpStatusCode.BadRequest, body);

        var owner = await sut.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwnerAnswer.NoTenant, owner.Answer);
        Assert.Null(owner.TenantId);
        Assert.Equal(reason, owner.Reason);
    }

    [Theory]
    [InlineData("https://login.microsoftonline.us/" + TenantId + "/v2.0")]
    [InlineData("https://login.partner.microsoftonline.cn/" + TenantId + "/v2.0")]
    public async Task A_tenant_of_another_Microsoft_cloud_is_no_tenant_here(string issuer)
    {
        var (sut, _) = Build(HttpStatusCode.OK, Document(issuer));

        var owner = await sut.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwnerAnswer.NoTenant, owner.Answer);
        Assert.Null(owner.TenantId);
    }

    // ---- No answer -----------------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "busy", "HTTP 500")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"error_codes\":[90002]}", "HTTP 503 AADSTS90002")]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error_codes\":[90002]}", "HTTP 429 AADSTS90002")]
    [InlineData(HttpStatusCode.NotFound, "{\"error_codes\":[90002]}", "HTTP 404 AADSTS90002")]
    [InlineData(HttpStatusCode.BadRequest, "<html>not json</html>", "HTTP 400")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"invalid_request\",\"error_codes\":[50059]}", "HTTP 400 AADSTS50059")]
    // The client follows no redirect, so a redirect is a status like any other.
    [InlineData(HttpStatusCode.Found, "", "HTTP 302")]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>", "the metadata is no readable JSON object")]
    [InlineData(HttpStatusCode.OK, "[]", "the metadata is no readable JSON object")]
    [InlineData(HttpStatusCode.OK, "", "the metadata is empty")]
    [InlineData(HttpStatusCode.OK, "null", "the metadata is empty")]
    [InlineData(HttpStatusCode.OK, "{}", "the metadata carries no issuer")]
    [InlineData(HttpStatusCode.OK, "{\"issuer\":42}", "the metadata carries no issuer")]
    public async Task An_unusable_answer_is_no_answer_with_its_reason(HttpStatusCode status, string body, string reason)
    {
        var (sut, _) = Build(status, body);

        var owner = await sut.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwner.Unanswered(reason), owner);
    }

    [Theory]
    // What the multi-tenant endpoints answer: a placeholder, no tenant.
    [InlineData("https://login.microsoftonline.com/{tenantid}/v2.0")]
    [InlineData("https://login.microsoftonline.com/common/v2.0")]
    [InlineData("https://login.microsoftonline.com/partner.example/v2.0")]
    [InlineData("")]
    // Close to the one accepted form, but not it.
    [InlineData("https://login.microsoftonline.com/" + TenantId + "/v2.0/")]
    [InlineData("https://login.microsoftonline.com/" + TenantId + "/v2.0?x=1")]
    [InlineData("https://login.microsoftonline.com/" + TenantId + "/")]
    [InlineData("https://login.microsoftonline.com/" + TenantId)]
    [InlineData("https://login.microsoftonline.com//" + TenantId + "/v2.0")]
    [InlineData("https://login.microsoftonline.com/x/" + TenantId + "/v2.0")]
    [InlineData("https://login.microsoftonline.com/{" + TenantId + "}/v2.0")]
    [InlineData("https://login.microsoftonline.com/6a6a35a230b24f2f9a1b6d9f1a2b3c4d0000/v2.0")]
    [InlineData("http://login.microsoftonline.com/" + TenantId + "/v2.0")]
    [InlineData("https://LOGIN.microsoftonline.com/" + TenantId + "/v2.0")]
    [InlineData("https://login.microsoftonline.com:443/" + TenantId + "/v2.0")]
    [InlineData("https://login.microsoftonline.com@other.example/" + TenantId + "/v2.0")]
    [InlineData(" https://login.microsoftonline.com/" + TenantId + "/v2.0")]
    [InlineData("https://sts.windows.net/" + TenantId + "/")]
    [InlineData("login.microsoftonline.com/" + TenantId + "/v2.0")]
    public async Task An_issuer_that_is_not_the_tenant_form_to_the_letter_is_no_answer(string issuer)
    {
        var (sut, _) = Build(HttpStatusCode.OK, Document(issuer));

        var owner = await sut.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwner.Unanswered("the issuer names no tenant"), owner);
    }

    [Fact]
    public async Task A_timeout_is_no_answer_not_an_exception()
    {
        var http = new StubHttpMessageHandler().WhenTimedOut(Discovery);
        var sut = new EntraDomainOwnerLookup(new StubHttpClientFactory(http), NullLogger<EntraDomainOwnerLookup>.Instance);

        var owner = await sut.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwner.Unanswered("timed out"), owner);
    }

    [Fact]
    public async Task An_answer_that_does_not_come_within_the_budget_is_no_answer()
    {
        var sut = new EntraDomainOwnerLookup(
            new SingleHandlerFactory(new NeverAnsweringHandler()), NullLogger<EntraDomainOwnerLookup>.Instance, TimeSpan.FromMilliseconds(50));

        var owner = await sut.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwner.Unanswered("timed out"), owner);
    }

    [Fact]
    public void The_budget_of_a_lookup_is_three_seconds()
        => Assert.Equal(TimeSpan.FromSeconds(3), EntraDomainOwnerLookup.DefaultBudget);

    [Fact]
    public async Task A_transport_error_is_no_answer_not_an_exception()
    {
        // The stub throws for a URL nobody scripted, the way a connection failure surfaces.
        var sut = new EntraDomainOwnerLookup(new StubHttpClientFactory(new StubHttpMessageHandler()), NullLogger<EntraDomainOwnerLookup>.Instance);

        var owner = await sut.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwnerAnswer.NoAnswer, owner.Answer);
    }

    [Fact]
    public async Task No_answer_is_logged_as_a_warning_with_the_domain_and_the_reason()
    {
        var logger = new Mock<ILogger<EntraDomainOwnerLookup>>();
        var http = new StubHttpMessageHandler().When(Discovery, HttpStatusCode.InternalServerError, "busy");

        await new EntraDomainOwnerLookup(new StubHttpClientFactory(http), logger.Object).LookupAsync(Upn);

        VerifyWarning(logger, Times.Once());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task A_tenant_and_no_tenant_are_answers_and_log_no_warning(HttpStatusCode status)
    {
        var logger = new Mock<ILogger<EntraDomainOwnerLookup>>();
        var http = new StubHttpMessageHandler().When(Discovery, status, status == HttpStatusCode.OK ? TenantDocument : DomainNotFoundBody);

        var owner = await new EntraDomainOwnerLookup(new StubHttpClientFactory(http), logger.Object).LookupAsync(Upn);

        Assert.NotEqual(EntraDomainOwnerAnswer.NoAnswer, owner.Answer);
        VerifyWarning(logger, Times.Never());
    }

    private static void VerifyWarning(Mock<ILogger<EntraDomainOwnerLookup>> logger, Times times)
        => logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state != null
                && state.ToString()!.Contains("[EntraDomainOwner]") && state.ToString()!.Contains("partner.example") && state.ToString()!.Contains("HTTP 500")),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    // ---- The answer type refuses unless it was filled in -----------------------------------------

    [Fact]
    public void An_answer_nobody_filled_in_is_no_answer_and_names_no_tenant()
    {
        var owner = default(EntraDomainOwner);

        Assert.Equal(EntraDomainOwnerAnswer.NoAnswer, owner.Answer);
        Assert.Null(owner.TenantId);
        Assert.False(owner.Names(TenantId));
        Assert.False(owner.Names(null));
    }

    [Fact]
    public async Task A_lookup_nobody_set_up_answers_no_answer()
    {
        var owner = await new Mock<IEntraDomainOwnerLookup>().Object.LookupAsync(Upn);

        Assert.Equal(EntraDomainOwnerAnswer.NoAnswer, owner.Answer);
    }

    [Fact]
    public void Names_is_true_for_the_named_tenant_only()
    {
        var owner = EntraDomainOwner.Of(Guid.Parse(TenantId));

        Assert.True(owner.Names(TenantId));
        Assert.True(owner.Names(TenantId.ToUpperInvariant()));
        Assert.False(owner.Names("11111111-2222-3333-4444-555555555555"));
        Assert.False(owner.Names(null));
        Assert.False(EntraDomainOwner.None("unknown").Names(TenantId));
        Assert.False(EntraDomainOwner.None("unknown").Names(null));
        Assert.False(EntraDomainOwner.Unanswered("timed out").Names(null));
    }

    // ---- Registration --------------------------------------------------------------------------

    [Fact]
    public void The_registered_client_follows_no_redirect()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEntraDiscoveryLookups();
        using var provider = services.BuildServiceProvider();

        HttpMessageHandler handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(EntraDiscoveryDocument.HttpClientName);
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;

        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
        Assert.IsType<EntraDomainOwnerLookup>(provider.GetRequiredService<IEntraDomainOwnerLookup>());
        Assert.IsType<EntraTenantRegionLookup>(provider.GetRequiredService<IEntraTenantRegionLookup>());
    }

    [Fact]
    public async Task Both_readers_of_the_document_ask_through_the_client_without_redirects()
    {
        var names = new List<string>();
        var factory = new NamingFactory(names, new StubHttpMessageHandler().When(Discovery, HttpStatusCode.OK, TenantDocument));

        await new EntraDomainOwnerLookup(factory, NullLogger<EntraDomainOwnerLookup>.Instance).LookupAsync(Upn);
        await new EntraTenantRegionLookup(factory).LookupAsync(TenantId, CancellationToken.None);

        Assert.Equal(new[] { EntraDiscoveryDocument.HttpClientName, EntraDiscoveryDocument.HttpClientName }, names);
    }

    private sealed class NeverAnsweringHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class NamingFactory(List<string> names, HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            names.Add(name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }
}

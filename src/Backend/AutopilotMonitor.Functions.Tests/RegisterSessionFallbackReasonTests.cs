using System.Reflection;
using AutopilotMonitor.Functions.Functions.Sessions;
using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Tests.Push;
using AutopilotMonitor.Shared.Models;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// An agent that registers at its fallback address names why
/// (<see cref="SessionRegistration.EndpointFallbackReason"/>). The value comes from the device: only
/// a well-formed word reaches the stored row, and the request row of the registration carries it, so
/// registrations with and without a reason are counted from one source.
/// </summary>
public class RegisterSessionFallbackReasonTests
{
    /// <summary>What the agent sends: the constants of the vocabulary it is compiled against.</summary>
    private static string[] AgentWords() => typeof(EndpointFallbackReason)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (string)field.GetRawConstantValue()!)
        .ToArray();

    public static TheoryData<string> WordsTheAgentSends()
    {
        var words = new TheoryData<string>();
        foreach (var word in AgentWords())
            words.Add(word);
        return words;
    }

    [Fact]
    public void The_agents_vocabulary_is_read()
    {
        // The theory below proves nothing over an empty list.
        var words = AgentWords();

        Assert.Contains(EndpointFallbackReason.Dns, words);
        Assert.True(words.Length >= 10, $"only {words.Length} words found");
    }

    [Theory]
    [MemberData(nameof(WordsTheAgentSends))]
    public void Every_word_the_agent_sends_is_kept_and_lands_on_the_request_row(string word)
    {
        var (registration, items) = Accept(word);

        Assert.Equal(word, registration.EndpointFallbackReason);
        Assert.Equal(word, Assert.Contains(RequestRowMarkers.EndpointFallbackReasonKey, items));
    }

    [Theory]
    [InlineData("proxy")]
    [InlineData("a")]
    [InlineData("handshake_reset_by_peer")]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghij")] // 40 characters
    public void A_well_formed_word_this_build_does_not_list_is_kept_too(string word)
    {
        var (registration, items) = Accept(word);

        Assert.Equal(word, registration.EndpointFallbackReason);
        Assert.Equal(word, Assert.Contains(RequestRowMarkers.EndpointFallbackReasonKey, items));
    }

    [Fact]
    public void White_space_around_a_word_is_cut_off()
    {
        var (registration, items) = Accept("  timeout\r\n");

        Assert.Equal("timeout", registration.EndpointFallbackReason);
        Assert.Equal("timeout", Assert.Contains(RequestRowMarkers.EndpointFallbackReasonKey, items));
    }

    [Theory]
    [InlineData("DNS")]
    [InlineData("Dns")]
    [InlineData("dns2")]
    [InlineData("server error")]
    [InlineData("server-error")]
    [InlineData("server.error")]
    [InlineData("_dns")]
    [InlineData("dns_")]
    [InlineData("server__error")]
    [InlineData("dns\nx-injected: 1")]
    [InlineData("tls\terror")]
    [InlineData("<script>")]
    [InlineData("dns' or '1'='1")]
    [InlineData("\u00fcnreachable")]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghijk")] // 41 characters
    public void Anything_that_is_no_reason_word_is_dropped_and_the_request_row_says_so(string sent)
    {
        var (registration, items) = Accept(sent);

        Assert.Null(registration.EndpointFallbackReason);
        Assert.Equal(RequestRowMarkers.EndpointFallbackReasonInvalid, Assert.Contains(RequestRowMarkers.EndpointFallbackReasonKey, items));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_registration_that_names_no_reason_leaves_the_request_row_alone(string? sent)
    {
        var (registration, items) = Accept(sent);

        Assert.Null(registration.EndpointFallbackReason);
        Assert.DoesNotContain(RequestRowMarkers.EndpointFallbackReasonKey, items);
    }

    [Fact]
    public void The_marker_of_a_dropped_value_can_never_be_sent_as_a_reason()
    {
        var (registration, _) = Accept(RequestRowMarkers.EndpointFallbackReasonInvalid);

        Assert.Null(registration.EndpointFallbackReason);
    }

    [Fact]
    public void The_shared_registration_core_takes_the_reason_before_it_stores()
    {
        // Source-level wiring pin, like the one for the StartedAt clamp: the cert-auth entry and the
        // bootstrap entry both run through ProcessRegisterAsync.
        var source = File.ReadAllText(RegisterSessionStartedAtClampTests.FindSource("Functions/Sessions/RegisterSessionFunction.cs"));
        var core = source.IndexOf("internal async Task<RegisterSessionOutput> ProcessRegisterAsync(", StringComparison.Ordinal);
        var accept = source.IndexOf("AcceptEndpointFallbackReason(req, registration);", StringComparison.Ordinal);
        var store = source.IndexOf("_sessionRepo.StoreSessionAsync(registration", StringComparison.Ordinal);

        Assert.True(core >= 0 && accept > core && store > accept,
            "AcceptEndpointFallbackReason must be invoked inside ProcessRegisterAsync before StoreSessionAsync.");
    }

    // ── The request row ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("dns", "dns")]
    [InlineData("client_certificate_not_received", "client_certificate_not_received")]
    [InlineData("NOT A WORD", RequestRowMarkers.EndpointFallbackReasonInvalid)]
    public async Task The_request_row_of_a_registration_carries_what_the_registration_made_of_the_reason(string sent, string expected)
    {
        var row = await RequestRowOfARegistrationAsync(sent);

        Assert.Equal(expected, row.Properties[RequestRowMarkers.EndpointFallbackReasonKey]);
    }

    [Fact]
    public async Task The_request_row_of_a_registration_without_a_reason_has_no_such_dimension()
    {
        var row = await RequestRowOfARegistrationAsync(sent: null);

        Assert.False(row.Properties.ContainsKey(RequestRowMarkers.EndpointFallbackReasonKey));
        // The row itself is there: the registrations without a reason are the denominator.
        Assert.Equal("POST RegisterSession", row.Name);
    }

    /// <summary>
    /// Runs the telemetry middleware around the step of the registration core that reads the
    /// reason, and returns the request row the middleware tracked.
    /// </summary>
    private static async Task<RequestTelemetry> RequestRowOfARegistrationAsync(string? sent)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("devices.example.net");
        http.Request.Path = "/api/agent/register-session";

        var items = new Dictionary<object, object> { ["HttpRequestContext"] = http };
        var definition = new Mock<FunctionDefinition>();
        definition.SetupGet(d => d.Name).Returns("RegisterSession");
        var context = new Mock<FunctionContext>();
        context.SetupGet(c => c.Items).Returns(items);
        context.SetupGet(c => c.FunctionDefinition).Returns(definition.Object);

        var channel = new PushDeliveryServiceTests.CapturingChannel();
        var sut = new RequestTelemetryMiddleware(PushDeliveryServiceTests.Telemetry(channel));

        await sut.Invoke(context.Object, running =>
        {
            RegisterSessionFunction.AcceptEndpointFallbackReason(
                Request(running), new SessionRegistration { EndpointFallbackReason = sent });
            return Task.CompletedTask;
        });

        return Assert.IsType<RequestTelemetry>(Assert.Single(channel.Items));
    }

    private static (SessionRegistration Registration, Dictionary<object, object> Items) Accept(string? sent)
    {
        var items = new Dictionary<object, object>();
        var context = new Mock<FunctionContext>();
        context.SetupGet(c => c.Items).Returns(items);
        var registration = new SessionRegistration { EndpointFallbackReason = sent };

        RegisterSessionFunction.AcceptEndpointFallbackReason(Request(context.Object), registration);

        return (registration, items);
    }

    private static HttpRequestData Request(FunctionContext context)
    {
        var request = new Mock<HttpRequestData>(context);
        request.SetupGet(r => r.Headers).Returns(new HttpHeadersCollection());
        return request.Object;
    }
}

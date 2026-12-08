using AutopilotMonitor.Functions.Middleware;
using Microsoft.AspNetCore.Http;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The URL of a request row (<see cref="RequestTelemetryMiddleware.RecordedUrl"/>, <see cref="RequestTelemetryMiddleware.RedactQuery"/>): the value of every
/// credential query parameter is replaced, matched by its decoded name the way the function reads it;
/// every other part of the query stays exactly as sent, so the row still says which call it was.
/// </summary>
public class RequestTelemetryRedactionTests
{
    [Theory]
    // The routes that take a credential from the query: download tickets and unsubscribe (t),
    // the delegation invitation preview (token), the Azure Monitor alert webhook (secret).
    [InlineData("?t=AbC123_-xyz", "?t=redacted")]
    [InlineData("?token=eyJhbGciOi.payload.sig", "?token=redacted")]
    [InlineData("?secret=s3cr3t%2Bvalue", "?secret=redacted")]
    // Names compare case-insensitively and decoded (%74 is t), like the query reader.
    [InlineData("?T=abc", "?T=redacted")]
    [InlineData("?%74=abc", "?%74=redacted")]
    [InlineData("?SECRET=abc", "?SECRET=redacted")]
    // Every occurrence, wherever it stands; the other parameters stay as sent.
    [InlineData("?tenantId=11111111-1111-1111-1111-111111111111&t=abc&days=7", "?tenantId=11111111-1111-1111-1111-111111111111&t=redacted&days=7")]
    [InlineData("?t=one&t=two", "?t=redacted&t=redacted")]
    [InlineData("?t=", "?t=redacted")]
    public void A_credential_value_never_reaches_the_row(string query, string expected)
        => Assert.Equal(expected, RequestTelemetryMiddleware.RedactQuery(query));

    [Theory]
    [InlineData("?tenantId=11111111-1111-1111-1111-111111111111&days=7")]
    [InlineData("?dateTo=2026-12-07&dryRun=true")]
    [InlineData("?tt=abc&at=def&tokens=x")]   // only exact names
    [InlineData("?t")]                         // a name without a value carries nothing
    [InlineData("?a=1&&b=2")]
    public void Other_queries_stay_exactly_as_sent(string query)
        => Assert.Equal(query, RequestTelemetryMiddleware.RedactQuery(query));

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("?", "?")]
    public void An_empty_query_stays_empty(string? query, string expected)
        => Assert.Equal(expected, RequestTelemetryMiddleware.RedactQuery(query));

    [Theory]
    [InlineData("?t=abc", "https://api.example.test/api/things?t=redacted")]
    [InlineData("", "https://api.example.test/api/things")]
    // A raw '#' (no browser sends one) stays %23 inside its value, as the function reads the query:
    // "t=" after it is part of x, not a fragment past the redaction.
    [InlineData("?x=1#t=abc", "https://api.example.test/api/things?x=1%23t=abc")]
    [InlineData("?x=1#&t=abc", "https://api.example.test/api/things?x=1%23&t=redacted")]
    public void The_row_url_carries_the_escaped_and_redacted_query(string query, string expected)
    {
        var request = new DefaultHttpContext().Request;
        request.Scheme = "https";
        request.Host = new HostString("api.example.test");
        request.Path = "/api/things";
        request.QueryString = new QueryString(query);

        Assert.Equal(expected, RequestTelemetryMiddleware.RecordedUrl(request));
    }
}

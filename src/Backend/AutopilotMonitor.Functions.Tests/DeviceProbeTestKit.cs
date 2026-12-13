using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>One request a <see cref="ScriptedProbeHandler"/> saw.</summary>
internal sealed record SeenProbeRequest(string Url, string? CorrelationId, bool? ConnectionClose);

/// <summary>
/// Answers per host, for the probes of the device addresses. Only an answer of the backend echoes
/// the correlation id of the request.
/// </summary>
internal sealed class ScriptedProbeHandler : HttpMessageHandler
{
    // A literal on purpose: what the probe sends is pinned here, not read from the code under test.
    internal const string CorrelationHeader = "X-Correlation-ID";

    private readonly Dictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _byHost =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SeenProbeRequest> _requests = new();

    /// <summary>The requests in the order they arrived. Two addresses can be asked at once.</summary>
    public IReadOnlyList<SeenProbeRequest> Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    /// <summary>An answer of the backend, with <paramref name="body"/> as its content when given.</summary>
    public ScriptedProbeHandler Backend(string host, HttpStatusCode status, string? body = null)
        => Script(host, (request, _) => Task.FromResult(Echoing(request, status, body)));

    /// <summary>An answer without the echo: a page of the platform, or of somebody else.</summary>
    public ScriptedProbeHandler Platform(string host, HttpStatusCode status, string? body = null)
        => Script(host, (_, _) =>
        {
            var response = new HttpResponseMessage(status);
            if (body != null)
                response.Content = new StringContent(body);
            return Task.FromResult(response);
        });

    /// <summary>An answer that carries a correlation id, but not the one this request sent.</summary>
    public ScriptedProbeHandler ForeignEcho(string host, HttpStatusCode status)
        => Script(host, (_, _) =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Add(CorrelationHeader, Guid.NewGuid().ToString("N"));
            return Task.FromResult(response);
        });

    public ScriptedProbeHandler Fails(string host, Exception exception)
        => Script(host, (_, _) => Task.FromException<HttpResponseMessage>(exception));

    /// <summary>Answers as the backend after <paramref name="delay"/>, and ends early when the caller gives up.</summary>
    public ScriptedProbeHandler Slow(string host, TimeSpan delay)
        => Script(host, async (request, ct) =>
        {
            await Task.Delay(delay, ct);
            return Echoing(request, HttpStatusCode.OK, body: null);
        });

    /// <summary>Answers as the backend once <paramref name="release"/> completes.</summary>
    public ScriptedProbeHandler Holds(string host, Task release)
        => Script(host, async (request, _) =>
        {
            await release;
            return Echoing(request, HttpStatusCode.OK, body: null);
        });

    private static HttpResponseMessage Echoing(HttpRequestMessage request, HttpStatusCode status, string? body)
    {
        var response = new HttpResponseMessage(status);
        if (body != null)
            response.Content = new StringContent(body);
        response.Headers.Add(CorrelationHeader, request.Headers.GetValues(CorrelationHeader).Single());
        return response;
    }

    private ScriptedProbeHandler Script(string host, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        _byHost[host] = answer;
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var seen = new SeenProbeRequest(
            request.RequestUri!.ToString(),
            request.Headers.TryGetValues(CorrelationHeader, out var ids) ? string.Join(",", ids) : null,
            request.Headers.ConnectionClose);
        lock (_requests) _requests.Add(seen);
        if (!_byHost.TryGetValue(request.RequestUri.Host, out var answer))
            throw new InvalidOperationException($"unscripted host {request.RequestUri.Host}");
        return answer(request, cancellationToken);
    }
}

/// <summary>Hands out clients over one handler and keeps the names they were asked for.</summary>
internal sealed class RecordingHttpClientFactory : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;
    private readonly List<string> _names = new();

    public IReadOnlyList<string> Names
    {
        get { lock (_names) return _names.ToArray(); }
    }

    public RecordingHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

    public HttpClient CreateClient(string name)
    {
        lock (_names) _names.Add(name);
        return new HttpClient(_handler, disposeHandler: false);
    }
}

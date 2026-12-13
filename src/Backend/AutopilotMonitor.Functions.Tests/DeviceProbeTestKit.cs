using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// One request a <see cref="ScriptedProbeHandler"/> saw. <see cref="CertificateInHeader"/>: the
/// value of the header the platform uses to hand the handshake certificate to the backend, when
/// the request itself carries one.
/// </summary>
internal sealed record SeenProbeRequest(string Url, string? CorrelationId, bool? ConnectionClose, string? CertificateInHeader);

/// <summary>
/// Answers per host, for the probes of the device addresses. Only an answer of the backend echoes
/// the correlation id of the request.
/// </summary>
internal sealed class ScriptedProbeHandler : HttpMessageHandler
{
    // A literal on purpose: what the probe sends is pinned here, not read from the code under test.
    internal const string CorrelationHeader = "X-Correlation-ID";
    internal const string CertificateHeader = "X-ARR-ClientCert";
    internal const string NamedCertificateHeader = "X-Client-Cert-Sha256";

    private ScriptedProbeHandler? _withCertificateInHeader;

    private readonly Dictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _byHost =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SeenProbeRequest> _requests = new();

    /// <summary>The requests in the order they arrived. Two addresses can be asked at once.</summary>
    public IReadOnlyList<SeenProbeRequest> Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    /// <summary>
    /// Answers to requests that carry a certificate in the platform's header. A host without one
    /// here answers such a request like any other.
    /// </summary>
    public ScriptedProbeHandler WithCertificateInHeader => _withCertificateInHeader ??= new ScriptedProbeHandler();

    /// <summary>An answer of the backend, with <paramref name="body"/> as its content when given.</summary>
    public ScriptedProbeHandler Backend(string host, HttpStatusCode status, string? body = null)
        => Script(host, (request, _) => Task.FromResult(Echoing(request, status, body)));

    /// <summary>
    /// The health route of the app for devices: 200 from the backend, naming the certificate it
    /// was handed. <paramref name="named"/> gets the value the request carries in the platform's
    /// header (null when it carries none) and returns the thumbprint to name, or null for none.
    /// </summary>
    public ScriptedProbeHandler BackendNaming(string host, Func<string?, string?> named)
        => Script(host, (request, _) =>
        {
            var response = Echoing(request, HttpStatusCode.OK, body: null);
            var sha256 = named(CertificateIn(request));
            if (sha256 != null)
                response.Headers.Add(NamedCertificateHeader, sha256);
            return Task.FromResult(response);
        });

    /// <summary>Any answer, for what the other scripts do not cover.</summary>
    public ScriptedProbeHandler Answers(string host, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
        => Script(host, answer);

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

    private static string? CertificateIn(HttpRequestMessage request)
        => request.Headers.TryGetValues(CertificateHeader, out var values) ? string.Join(",", values) : null;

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
        var certificateInHeader = CertificateIn(request);
        var seen = new SeenProbeRequest(
            request.RequestUri!.ToString(),
            request.Headers.TryGetValues(CorrelationHeader, out var ids) ? string.Join(",", ids) : null,
            request.Headers.ConnectionClose,
            certificateInHeader);
        lock (_requests) _requests.Add(seen);
        var host = request.RequestUri.Host;
        if (certificateInHeader != null
            && _withCertificateInHeader != null
            && _withCertificateInHeader._byHost.TryGetValue(host, out var answerWithCertificate))
        {
            return answerWithCertificate(request, cancellationToken);
        }

        if (!_byHost.TryGetValue(host, out var answer))
            throw new InvalidOperationException($"unscripted host {host}");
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

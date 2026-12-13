#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Transport;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Harness
{
    /// <summary>What a scripted host does with one request.</summary>
    internal delegate Task<HttpResponseMessage> HostAnswer(HttpRequestMessage request, CancellationToken abort);

    /// <summary>The answers a backend address can give, for the scripts of <see cref="HostRoutingHandler"/>.</summary>
    internal static class HostAnswers
    {
        /// <summary>
        /// Ends a call that nothing aborts or abandons, so a missing time limit fails its test
        /// instead of hanging the run.
        /// </summary>
        public static readonly TimeSpan SafetyNet = TimeSpan.FromSeconds(15);

        /// <summary>An answer of the backend: it echoes the request's correlation id.</summary>
        public static HostAnswer FromBackend(HttpStatusCode status, string? body = null, int? retryAfterSeconds = null) =>
            (request, _) =>
            {
                var response = new HttpResponseMessage(status);
                if (body != null) response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                if (request.Headers.TryGetValues(ResponseOriginClassifier.CorrelationIdHeader, out var ids))
                    response.Headers.TryAddWithoutValidation(ResponseOriginClassifier.CorrelationIdHeader, ids);
                if (retryAfterSeconds.HasValue)
                    response.Headers.TryAddWithoutValidation("Retry-After", retryAfterSeconds.Value.ToString());
                return Task.FromResult(response);
            };

        /// <summary>An answer of something on the network path or of the platform: no echo.</summary>
        public static HostAnswer NotFromBackend(HttpStatusCode status, string? body = null, string mediaType = "text/html") =>
            (_, __) =>
            {
                var response = new HttpResponseMessage(status);
                if (body != null) response.Content = new StringContent(body, Encoding.UTF8, mediaType);
                return Task.FromResult(response);
            };

        public static HostAnswer Fails(Exception failure) => (_, __) => Task.FromException<HttpResponseMessage>(failure);

        /// <summary>
        /// An answer behind a redirect: the request's URI points at <paramref name="targetUrl"/>,
        /// as .NET Framework has rewritten it by the time the response of a followed redirect is
        /// there. Whoever reads the host of a call from the request afterwards gets the target.
        /// </summary>
        public static HostAnswer RedirectedTo(string targetUrl, HostAnswer answer) =>
            (request, abort) =>
            {
                request.RequestUri = new Uri(targetUrl);
                return answer(request, abort);
            };

        /// <summary>A call that ends only when it is aborted; <paramref name="aborted"/> hears the abort.</summary>
        public static HostAnswer HangsUntilAborted(Action? aborted = null) =>
            async (_, abort) =>
            {
                try
                {
                    await Task.Delay(SafetyNet, abort).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    aborted?.Invoke();
                    throw;
                }
                throw new InvalidOperationException("The call was never aborted.");
            };

        /// <summary>The answer arrives after <paramref name="delay"/>.</summary>
        public static HostAnswer After(TimeSpan delay, HostAnswer answer) =>
            async (request, abort) =>
            {
                await Task.Delay(delay, abort).ConfigureAwait(false);
                return await answer(request, abort).ConfigureAwait(false);
            };
    }

    /// <summary>
    /// Answers by host from a script per host. The last answer of a script repeats; a host
    /// without a script fails the call, and the call is recorded either way.
    /// </summary>
    internal sealed class HostRoutingHandler : HttpMessageHandler
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, Queue<HostAnswer>> _scripts =
            new Dictionary<string, Queue<HostAnswer>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Uri> _calls = new List<Uri>();
        private readonly TaskCompletionSource<bool> _released = new TaskCompletionSource<bool>();

        /// <summary>Replaces the script of the host of <paramref name="baseUrl"/>.</summary>
        public void At(string baseUrl, params HostAnswer[] answers)
        {
            lock (_gate) _scripts[new Uri(baseUrl).Host] = new Queue<HostAnswer>(answers);
        }

        public IReadOnlyList<Uri> Calls
        {
            get { lock (_gate) return _calls.ToArray(); }
        }

        public IReadOnlyList<Uri> CallsTo(string baseUrl)
        {
            var host = new Uri(baseUrl).Host;
            lock (_gate) return _calls.Where(call => string.Equals(call.Host, host, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        /// <summary>A call that ignores its abort and ends only when the handler is disposed.</summary>
        public HostAnswer HangsWhateverHappens() =>
            async (_, __) =>
            {
                await Task.WhenAny(_released.Task, Task.Delay(HostAnswers.SafetyNet)).ConfigureAwait(false);
                throw new InvalidOperationException("The call was never given up.");
            };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HostAnswer? answer = null;
            lock (_gate)
            {
                _calls.Add(request.RequestUri!);
                if (_scripts.TryGetValue(request.RequestUri!.Host, out var script) && script.Count > 0)
                    answer = script.Count > 1 ? script.Dequeue() : script.Peek();
            }

            if (answer == null)
                throw new InvalidOperationException($"No answer scripted for {request.RequestUri!.Host}.");

            var response = await answer(request, cancellationToken).ConfigureAwait(false);
            response.RequestMessage = request;   // as HttpClientHandler does
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            _released.TrySetResult(true);
            base.Dispose(disposing);
        }
    }
}

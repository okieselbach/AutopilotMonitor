using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Transport;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Security;
using Newtonsoft.Json;

namespace AutopilotMonitor.Agent.V2.Core.Monitoring.Transport
{
    /// <summary>
    /// Thin RPC client for the four backend endpoints that are not part of the telemetry-upload
    /// path: <c>POST /api/agent/register-session</c>, <c>GET /api/agent/config</c>,
    /// <c>POST /api/agent/upload-url</c> (diagnostics SAS), <c>POST /api/agent/error</c>.
    /// <para>
    /// Pipeline-agnostic: the caller supplies a fully configured <see cref="HttpClient"/> via the
    /// constructor (built in <c>BackendClientFactory</c> with optional client cert,
    /// gzip/deflate decompression, <c>NetworkMetricsRecordingHandler</c> and User-Agent already
    /// wired). Disposal of the HttpClient transfers to this client so the existing
    /// <c>TerminationPipeline</c> contract stays intact.
    /// </para>
    /// <para>
    /// Network counters (<see cref="NetworkMetrics"/>) are recorded by the
    /// <see cref="NetworkMetricsRecordingHandler"/> in the HttpClient pipeline — no inline
    /// counting in this class. The handler treats every non-2xx as <c>failed=true</c>, matching
    /// the legacy semantics where <c>EnsureSuccessStatusCode</c> would have triggered the
    /// failed branch.
    /// </para>
    /// <para>
    /// The address of every call comes from a <see cref="BackendEndpointSelector"/>. With two
    /// addresses the first config fetch of the process chooses between them
    /// (<see cref="ChooseEndpointAsync"/>).
    /// </para>
    /// <para>
    /// A client that authenticates with the bootstrap token sends each of the four calls to its
    /// <c>/api/bootstrap</c> route: a token is never sent to a certificate route.
    /// </para>
    /// </summary>
    public class BackendApiClient : IDisposable
    {
        /// <summary>
        /// Timeout of the client behind every backend call. The backend's device-check budget and
        /// <see cref="DefaultEndpointProbeTimeout"/> are sized against it.
        /// </summary>
        internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Seconds the probe limit keeps above the backend's device-check budget: the connection
        /// with the client certificate, a cold start of the backend and the way back.
        /// </summary>
        internal const int EndpointProbeHeadroomSeconds = 5;

        /// <summary>
        /// Time limit of a call that tries an address the run does not stand on: the preferred
        /// address at start, an address the config named, and the address of a certificate
        /// handoff. The call is a config fetch, on which the backend may spend its whole
        /// device-check budget before it answers, and its "come back later" proves the address.
        /// A limit below that budget turns a slow device check into a fallback, so the limit is
        /// derived from the budget; with the abort grace it stays below
        /// <see cref="RequestTimeout"/>. A device that cannot use the address waits this long
        /// once per process start.
        /// </summary>
        internal static readonly TimeSpan DefaultEndpointProbeTimeout =
            TimeSpan.FromSeconds(DeviceValidationTiming.ChainBudgetSeconds + EndpointProbeHeadroomSeconds);

        internal static readonly TimeSpan DefaultEndpointProbeAbortGrace = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Longest time the first config fetch of a process takes without a retry: the probe of
        /// the preferred address, then one call at the fallback address. A caller that bounds
        /// its wait for the config below this gives up while the choice between the two
        /// addresses is still open.
        /// </summary>
        internal static readonly TimeSpan LongestFirstConfigFetch =
            DefaultEndpointProbeTimeout + DefaultEndpointProbeAbortGrace + RequestTimeout;

        private readonly HttpClient _httpClient;
        private readonly BackendEndpointSelector _endpoints;
        private readonly string _manufacturer;
        private readonly string _model;
        private readonly string _serialNumber;
        private readonly bool _useBootstrapTokenAuth;
        private readonly string _bootstrapToken;
        private readonly string _agentVersion;
        private readonly Logging.AgentLogger _logger;
        private readonly ServerCertificateObserver _serverCertificates;

        /// <summary>Test seam for the time limit of a call that tries an address.</summary>
        internal TimeSpan EndpointProbeTimeout { get; set; } = DefaultEndpointProbeTimeout;

        /// <summary>How long a call may take to notice its abort before the wait for it ends anyway.</summary>
        internal TimeSpan EndpointProbeAbortGrace { get; set; } = DefaultEndpointProbeAbortGrace;

        /// <summary>
        /// Protected ctor for testability — <c>SessionRegistrationHelperTests.FakeApiClient</c>
        /// subclasses this and overrides <see cref="RegisterSessionAsync"/> without spinning up
        /// any HTTP plumbing.
        /// </summary>
        protected BackendApiClient() { }

        /// <summary>A client with a single address.</summary>
        /// <param name="serverCertificates">
        /// Observer installed on the <paramref name="httpClient"/>'s handler; its issuer becomes
        /// evidence on a 401/403 that did not come from the backend. Null = no evidence.
        /// </param>
        public BackendApiClient(
            HttpClient httpClient,
            string baseUrl,
            string manufacturer,
            string model,
            string serialNumber,
            bool useBootstrapTokenAuth,
            string bootstrapToken,
            string agentVersion,
            Logging.AgentLogger logger,
            ServerCertificateObserver serverCertificates = null)
            : this(
                httpClient,
                SingleEndpoint(httpClient, baseUrl),
                manufacturer,
                model,
                serialNumber,
                useBootstrapTokenAuth,
                bootstrapToken,
                agentVersion,
                logger,
                serverCertificates)
        {
        }

        /// <param name="endpoints">
        /// The address of each call. Shared with the other backend clients of the process, so the
        /// address this client chooses at start holds for all of them.
        /// </param>
        /// <param name="serverCertificates">
        /// Observer installed on the <paramref name="httpClient"/>'s handler; its issuer becomes
        /// evidence on a 401/403 that did not come from the backend. Null = no evidence.
        /// </param>
        public BackendApiClient(
            HttpClient httpClient,
            BackendEndpointSelector endpoints,
            string manufacturer,
            string model,
            string serialNumber,
            bool useBootstrapTokenAuth,
            string bootstrapToken,
            string agentVersion,
            Logging.AgentLogger logger,
            ServerCertificateObserver serverCertificates = null)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
            _manufacturer = manufacturer;
            _model = model;
            _serialNumber = serialNumber;
            _useBootstrapTokenAuth = useBootstrapTokenAuth;
            _bootstrapToken = bootstrapToken;
            _agentVersion = agentVersion;
            _logger = logger;
            _serverCertificates = serverCertificates;
        }

        // Keeps the argument checks of the single-address constructor in their order.
        private static BackendEndpointSelector SingleEndpoint(HttpClient httpClient, string baseUrl)
        {
            if (httpClient == null) throw new ArgumentNullException(nameof(httpClient));
            if (string.IsNullOrEmpty(baseUrl)) throw new ArgumentException("baseUrl is mandatory.", nameof(baseUrl));
            return new BackendEndpointSelector(baseUrl);
        }

        /// <summary>
        /// Registers a new enrollment session.
        /// <para>
        /// <c>virtual</c> so test doubles (e.g. <c>SessionRegistrationHelperTests.FakeApiClient</c>)
        /// can intercept the HTTP call without spinning up a real mTLS stack. Production path is
        /// unchanged — the virtual dispatch cost is negligible vs. the network round-trip.
        /// </para>
        /// <para>
        /// Stamps <see cref="SessionRegistration.EndpointFallbackReason"/> for every attempt, so a
        /// retry after the run left the preferred address names the reason. The attempt that
        /// itself moves the run is sent without it; the session event of the move reports that one.
        /// </para>
        /// </summary>
        public virtual async Task<RegisterSessionResponse> RegisterSessionAsync(SessionRegistration registration)
        {
            registration.EndpointFallbackReason = _endpoints.Fallback?.Reason;
            var request = new RegisterSessionRequest { Registration = registration };
            var endpoint = _useBootstrapTokenAuth
                ? Constants.ApiEndpoints.BootstrapRegisterSession
                : Constants.ApiEndpoints.RegisterSession;

            return await PostAsync<RegisterSessionRequest, RegisterSessionResponse>(endpoint, request).ConfigureAwait(false);
        }

        /// <summary>
        /// Fetches the agent configuration (collector toggles + gather rules) from the backend.
        /// Retries up to 3 times on 503 (with Retry-After honored, capped at 120s).
        /// <para>
        /// With two addresses the first fetch of the process also chooses between them
        /// (<see cref="ChooseEndpointAsync"/>). Its answer is the configuration: there is no
        /// second fetch.
        /// </para>
        /// </summary>
        public async Task<AgentConfigResponse> GetAgentConfigAsync(string tenantId)
        {
            var pathAndQuery = ConfigPathAndQuery(tenantId);
            Func<string, HttpRequestMessage> build =
                baseUrl => new HttpRequestMessage(HttpMethod.Get, baseUrl + pathAndQuery);

            const int maxAttempts = 3;
            const int maxRetryAfterSeconds = 120;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                _logger?.Debug($"GetAgentConfigAsync: GET {pathAndQuery} (attempt {attempt}/{maxAttempts})");

                using (var exchange = _endpoints.AwaitsStartDecision
                    ? await ChooseEndpointAsync(build, "GetAgentConfigAsync").ConfigureAwait(false)
                    : await ExchangeAsync(build, "GetAgentConfigAsync").ConfigureAwait(false))
                {
                    var response = exchange.ResponseOrThrow();
                    if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable && attempt < maxAttempts)
                    {
                        var retryAfterSeconds = 30;
                        if (response.Headers.TryGetValues("Retry-After", out var retryValues) &&
                            int.TryParse(retryValues.FirstOrDefault(), out var parsedRetry))
                        {
                            retryAfterSeconds = Math.Min(parsedRetry, maxRetryAfterSeconds);
                        }

                        _logger?.Warning($"GetAgentConfigAsync: 503 Service Unavailable (attempt {attempt}/{maxAttempts}). Retrying in {retryAfterSeconds}s...");
                        await Task.Delay(retryAfterSeconds * 1000).ConfigureAwait(false);
                        continue;
                    }

                    await ThrowOnAuthFailureAsync(response, exchange.CorrelationId, exchange.Host).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    var responseJson = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return JsonConvert.DeserializeObject<AgentConfigResponse>(responseJson);
                }
            }

            throw new Exception("GetAgentConfigAsync: backend returned 503 after all retry attempts");
        }

        private string ConfigPathAndQuery(string tenantId)
        {
            var configEndpoint = _useBootstrapTokenAuth
                ? Constants.ApiEndpoints.BootstrapGetAgentConfig
                : Constants.ApiEndpoints.GetAgentConfig;
            return $"{configEndpoint}?tenantId={Uri.EscapeDataString(tenantId)}";
        }

        /// <summary>
        /// The config of the address in use named <paramref name="target"/> as this device's
        /// address. Fetches the config there once, within <see cref="EndpointProbeTimeout"/>, and
        /// only a config of the backend moves the run to it
        /// (<see cref="BackendEndpointSelector.UseTarget"/>). Any other outcome returns null and
        /// changes nothing: the run has an address that works, so a rejection or an outage at
        /// the named one is no verdict on the device and no reason to leave. Never throws;
        /// counted by no failure tracker and reported by no error channel.
        /// <para>
        /// A client that authenticates with the bootstrap token never tries: the token would go
        /// to an address that only a config named.
        /// </para>
        /// </summary>
        public async Task<AgentConfigResponse> TryMoveToAsync(string tenantId, string target)
        {
            var staying = _endpoints.Current;
            if (_useBootstrapTokenAuth)
            {
                _logger?.Warning(
                    $"Endpoint migration signal ignored — this device authenticates with the bootstrap token, " +
                    $"which is never sent to a named address ({target}). Staying with {staying} for this run.");
                return null;
            }

            string notUsable;
            try
            {
                using (var exchange = await FetchConfigOnceAtAsync(tenantId, target).ConfigureAwait(false))
                {
                    notUsable = DescribeUnusableTarget(exchange);
                    if (notUsable == null)
                    {
                        var responseJson = await exchange.Response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var config = JsonConvert.DeserializeObject<AgentConfigResponse>(responseJson);
                        if (config != null)
                        {
                            _endpoints.UseTarget(target);
                            _logger?.Warning(
                                $"Endpoint migration: {target}, the address the backend named for this device, answered. " +
                                $"Using it for this run instead of {staying}.");
                            return config;
                        }

                        notUsable = "no configuration in the answer";
                    }
                }
            }
            catch (Exception ex)
            {
                notUsable = $"{ex.GetType().Name}: {ex.Message}";
            }

            _logger?.Warning(
                $"Endpoint migration: {target}, the address the backend named for this device, is not usable ({notUsable}). " +
                $"Staying with {staying} for this run.");
            return null;
        }

        /// <summary>
        /// Asks <paramref name="address"/> for the config once, within
        /// <see cref="EndpointProbeTimeout"/>, and says what the answer means for the way this
        /// client authenticates. The address of the run stays as it is. Never throws; counted by
        /// no failure tracker and reported by no error channel.
        /// <para>
        /// The request is the config fetch of a start, built by the same code: what the backend
        /// accepts here it accepts from a start of this client too.
        /// </para>
        /// </summary>
        public async Task<AuthenticationProbe> ProbeAuthenticationAsync(string tenantId, string address)
        {
            try
            {
                using (var exchange = await FetchConfigOnceAtAsync(tenantId, address).ConfigureAwait(false))
                {
                    var notAccepted = DescribeUnusableTarget(exchange);
                    if (notAccepted == null) return AuthenticationProbe.Accepted;

                    // The address proved itself without sending a config: the backend refused
                    // the client or asked it to come back later.
                    if (exchange.Answer.ProvesEndpoint && !exchange.Response.IsSuccessStatusCode)
                    {
                        return IsAuthFailureStatus(exchange.Response.StatusCode)
                            ? AuthenticationProbe.Refused(notAccepted)
                            : AuthenticationProbe.Busy(notAccepted);
                    }

                    return AuthenticationProbe.NoAnswer(notAccepted);
                }
            }
            catch (Exception ex)
            {
                return AuthenticationProbe.NoAnswer($"{ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>One config fetch at an address the run does not stand on.</summary>
        private Task<Exchange> FetchConfigOnceAtAsync(string tenantId, string address)
        {
            var pathAndQuery = ConfigPathAndQuery(tenantId);
            return ExchangeOnceAsync(
                address,
                baseUrl => new HttpRequestMessage(HttpMethod.Get, baseUrl + pathAndQuery),
                "GetAgentConfigAsync",
                EndpointProbeTimeout,
                quiet: true);
        }

        /// <summary>
        /// Why the answer of <see cref="FetchConfigOnceAtAsync"/> cannot be the backend's config;
        /// null when it can. Stricter than the choice at start, because a caller gives something
        /// up on a config (the address that works, or the bootstrap token): of the 2xx answers
        /// only one with the backend's echo counts.
        /// </summary>
        private static string DescribeUnusableTarget(Exchange exchange)
        {
            var answer = exchange.Answer;
            if (answer.FailureReason != null) return $"{answer.FailureReason}: {answer.Detail}";

            // The backend answered, or a 2xx came without its echo.
            var response = exchange.Response;
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode) return $"http {status} from the backend";
            return ResponseOriginClassifier.EchoesCorrelationId(response, exchange.CorrelationId)
                ? null
                : $"http {status} without the backend's echo";
        }

        /// <summary>
        /// Requests a short-lived SAS URL for diagnostics package upload. Called just before
        /// upload so the URL is never stored in config or on disk.
        /// </summary>
        public async Task<GetDiagnosticsUploadUrlResponse> GetDiagnosticsUploadUrlAsync(
            string tenantId, string sessionId, string fileName)
        {
            var request = new GetDiagnosticsUploadUrlRequest
            {
                TenantId = tenantId,
                SessionId = sessionId,
                FileName = fileName
            };
            var endpoint = _useBootstrapTokenAuth
                ? Constants.ApiEndpoints.BootstrapGetDiagnosticsUploadUrl
                : Constants.ApiEndpoints.GetDiagnosticsUploadUrl;

            return await PostAsync<GetDiagnosticsUploadUrlRequest, GetDiagnosticsUploadUrlResponse>(endpoint, request).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends a critical error report to the emergency channel endpoint.
        /// Fire-and-forget: swallows all exceptions so a failure here never cascades.
        /// Default 5-second per-request timeout so it cannot block the upload loop; the
        /// emergency-break path passes a longer <paramref name="timeout"/> because its first
        /// request of a freshly booted process pays cold TLS + DNS + a possible backend
        /// cold start (observed 503s take well over 5 s).
        /// Returns <c>true</c> when the HTTP round-trip completed (the endpoint answers 200 for
        /// every report it receives), <c>false</c> on timeout/transport failure or when a
        /// 401/403 came from something other than the backend (the report never arrived) — the
        /// caller-side anti-flood layer uses this to decide whether the report counts as delivered.
        /// <para>
        /// A report that does not arrive at the preferred address is sent once to the fallback
        /// address, whatever has been decided: the report of the session-age break runs before any
        /// config fetch has chosen an address. With the fallback address behind it, the preferred
        /// address counts only an answer of the backend as arrived; the lenient rule above holds
        /// at the last address a report is sent to.
        /// </para>
        /// Virtual for tests.
        /// </summary>
        public virtual async Task<bool> ReportAgentErrorAsync(AgentErrorReport report, TimeSpan? timeout = null)
        {
            try
            {
                var errorEndpoint = _useBootstrapTokenAuth
                    ? Constants.ApiEndpoints.BootstrapReportError
                    : Constants.ApiEndpoints.ReportAgentError;
                var json = JsonConvert.SerializeObject(report);

                var baseUrl = _endpoints.Current;
                var fallbackUrl = _endpoints.FallbackFor(baseUrl);
                if (await TryReportAgentErrorAsync(
                        baseUrl, errorEndpoint, json, report.TenantId, timeout, anotherAddressFollows: fallbackUrl != null).ConfigureAwait(false))
                    return true;

                return fallbackUrl != null
                    && await TryReportAgentErrorAsync(
                        fallbackUrl, errorEndpoint, json, report.TenantId, timeout, anotherAddressFollows: false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Debug($"ReportAgentErrorAsync: emergency channel failed: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> TryReportAgentErrorAsync(
            string baseUrl, string errorEndpoint, string json, string tenantId, TimeSpan? timeout, bool anotherAddressFollows)
        {
            try
            {
                using (var httpRequest = new HttpRequestMessage(HttpMethod.Post, baseUrl + errorEndpoint)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                })
                {
                    // Backend security validation requires tenant id before parsing the body.
                    httpRequest.Headers.Add("X-Tenant-Id", tenantId);
                    var correlationId = AddSecurityHeaders(httpRequest);

                    using (var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5)))
                    using (var response = await _httpClient.SendAsync(httpRequest, cts.Token).ConfigureAwait(false))
                    {
                        if (anotherAddressFollows)
                        {
                            // The route answers with an empty 200. Without the echo only that counts
                            // here (a proxy may drop the header): the page of the platform or of a
                            // proxy must not keep the report from the other address.
                            if (ResponseOriginClassifier.EchoesCorrelationId(response, correlationId)
                                || (response.IsSuccessStatusCode
                                    && await ResponseOriginClassifier.HasEmptyBodyAsync(response).ConfigureAwait(false)))
                                return true;

                            _logger?.Debug(
                                $"ReportAgentErrorAsync: http {(int)response.StatusCode} from {httpRequest.RequestUri?.Host} did not come from the backend " +
                                "— trying the other address.");
                            return false;
                        }

                        // Every status counts as delivered (unchanged) — except a 401/403 without the
                        // backend's correlation echo: then the report never reached the backend.
                        if (!IsAuthFailureStatus(response.StatusCode))
                            return true;

                        var body = await ResponseOriginClassifier.ReadBodyPrefixAsync(response).ConfigureAwait(false);
                        var classification = ResponseOriginClassifier.Classify(response, correlationId, body);
                        if (!classification.IsForeign)
                            return true;

                        _logger?.Debug(
                            $"ReportAgentErrorAsync: http {(int)response.StatusCode} from {httpRequest.RequestUri?.Host} did not come from the backend " +
                            $"({classification.ForeignReason}) — report not delivered.");
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Debug($"ReportAgentErrorAsync: emergency channel failed at {baseUrl}: {ex.Message}");
                return false;
            }
        }

        private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest data)
        {
            var json = JsonConvert.SerializeObject(data);
            Func<string, HttpRequestMessage> build = baseUrl => new HttpRequestMessage(HttpMethod.Post, baseUrl + path)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

            using (var exchange = await ExchangeAsync(build, "PostAsync").ConfigureAwait(false))
            {
                var response = exchange.ResponseOrThrow();
                await ThrowOnAuthFailureAsync(response, exchange.CorrelationId, exchange.Host).ConfigureAwait(false);
                await ThrowOnCodedConflictAsync(response).ConfigureAwait(false);
                ThrowOnSessionGone(response, exchange.CorrelationId);
                response.EnsureSuccessStatusCode();

                var responseJson = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonConvert.DeserializeObject<TResponse>(responseJson);
            }
        }

        /// <summary>One call and its outcome: a response, or the failure that ended the call.</summary>
        private sealed class Exchange : IDisposable
        {
            private readonly HttpRequestMessage _request;
            private readonly Exception _failure;

            public Exchange(
                HttpRequestMessage request,
                string correlationId,
                string host,
                HttpResponseMessage response,
                Exception failure,
                EndpointAnswer answer)
            {
                _request = request;
                _failure = failure;
                CorrelationId = correlationId;
                Host = host;
                Response = response;
                Answer = answer;
            }

            public string CorrelationId { get; }

            /// <summary>
            /// Host the call was made for, read before the send: the handler rewrites the request's
            /// URI to the target of a redirect once the response is there.
            /// </summary>
            public string Host { get; }

            /// <summary>Null when the call got no response.</summary>
            public HttpResponseMessage Response { get; }

            /// <summary>What the call showed about its address.</summary>
            public EndpointAnswer Answer { get; }

            /// <summary>The response; rethrows the failure of a call that got none, with its stack.</summary>
            public HttpResponseMessage ResponseOrThrow()
            {
                if (_failure != null) ExceptionDispatchInfo.Capture(_failure).Throw();
                return Response;
            }

            /// <summary>
            /// The same call as one that failed in transit: a response the backend did not write
            /// is released and replaced by a failure that names what answered instead.
            /// </summary>
            public Exchange WithoutVerdict()
            {
                if (Response == null) return this;

                var failure = new HttpRequestException(
                    $"No answer of the backend at {Host ?? "(unknown host)"}: {Answer.Detail} ({Answer.FailureReason}).");
                Response.Dispose();
                return new Exchange(_request, CorrelationId, Host, response: null, failure: failure, answer: Answer);
            }

            public void Dispose()
            {
                Response?.Dispose();
                _request.Dispose();
            }
        }

        /// <summary>
        /// One call to the address in use.
        /// <para>
        /// While the run stands on the preferred address and has a fallback address, a call the
        /// backend did not answer there is no verdict on the device: a platform or proxy page
        /// surfaces as a failed send, counted by no failure tracker. Once the backend has not
        /// answered there for the outage time (<see cref="BackendEndpointSelector.NoteNoBackendAnswer"/>)
        /// the same call is repeated at the fallback address. An answer of the backend there moves
        /// the run for good; anything else is returned as it is and handled like every answer at
        /// that address.
        /// </para>
        /// </summary>
        private async Task<Exchange> ExchangeAsync(Func<string, HttpRequestMessage> build, string operationName)
        {
            var baseUrl = _endpoints.Current;
            var first = await ExchangeOnceAsync(baseUrl, build, operationName).ConfigureAwait(false);
            if (first.Answer.BackendAnswered)
            {
                _endpoints.NoteBackendAnswer(baseUrl);
                return first;
            }

            if (!_endpoints.CanFallBackFrom(baseUrl)) return first;

            var fallback = _endpoints.NoteNoBackendAnswer(baseUrl);
            if (fallback == null) return first.WithoutVerdict();

            using (first)
            {
                var second = await ExchangeOnceAsync(fallback, build, operationName).ConfigureAwait(false);
                if (second.Answer.BackendAnswered)
                    _endpoints.SwitchToFallbackMidRun(first.Answer.FailureReason, first.Answer.Detail);
                return second;
            }
        }

        /// <summary>
        /// The call that chooses between the two addresses at start: the preferred address first,
        /// within <see cref="EndpointProbeTimeout"/>, then the fallback address. The first address
        /// whose answer proves it (<see cref="EndpointAnswer.ProvesEndpoint"/>) holds, and a verdict
        /// of the backend on the device is never retried at the other address. When neither
        /// proves itself the outcome at the fallback address is returned and the choice stays
        /// open for the next round.
        /// <para>
        /// A 401/403 at the fallback address that the backend did not write is returned as a
        /// failed send unless the preferred address was answered by the network path as well
        /// (<see cref="EndpointAnswer.PathAnsweredInstead"/>). As an auth failure it would end
        /// the rounds of the caller, which never retries one, and the run would stay at the
        /// fallback address without asking the preferred one again.
        /// </para>
        /// <para>
        /// The failure at the preferred address is expected on some networks: it is logged
        /// quietly, counted by no failure tracker and reported by no error channel.
        /// </para>
        /// </summary>
        private async Task<Exchange> ChooseEndpointAsync(Func<string, HttpRequestMessage> build, string operationName)
        {
            var preferred = _endpoints.Preferred;
            var fallback = _endpoints.FallbackBaseUrl;

            var probe = await ExchangeOnceAsync(preferred, build, operationName, EndpointProbeTimeout, quiet: true).ConfigureAwait(false);
            if (probe.Answer.ProvesEndpoint || fallback == null)
            {
                if (probe.Answer.ProvesEndpoint) _endpoints.SettleOnPreferred();
                return probe;
            }

            using (probe)
            {
                _logger?.Debug(
                    $"Backend address {preferred} did not prove usable ({probe.Answer.FailureReason}: {probe.Answer.Detail}); trying {fallback}.");

                var second = await ExchangeOnceAsync(fallback, build, operationName).ConfigureAwait(false);
                if (!second.Answer.ProvesEndpoint)
                {
                    _endpoints.RememberFailedStartRound(probe.Answer.FailureReason, second.Answer.FailureReason);

                    // A 401/403 that does not prove the address is one the backend did not write.
                    if (!probe.Answer.PathAnsweredInstead
                        && second.Response != null
                        && IsAuthFailureStatus(second.Response.StatusCode))
                        return second.WithoutVerdict();
                }
                else if (_endpoints.SettleOnFallback(probe.Answer.FailureReason, probe.Answer.Detail))
                {
                    _logger?.Warning(
                        $"Backend address {preferred} is not usable ({probe.Answer.FailureReason}: {probe.Answer.Detail}). " +
                        $"Using {fallback} for this run.");
                }
                return second;
            }
        }

        private async Task<Exchange> ExchangeOnceAsync(
            string baseUrl,
            Func<string, HttpRequestMessage> build,
            string operationName,
            TimeSpan? timeLimit = null,
            bool quiet = false)
        {
            var request = build(baseUrl);
            var correlationId = AddSecurityHeaders(request);
            var host = request.RequestUri?.Host;

            HttpResponseMessage response;
            try
            {
                response = await SendAsync(
                    request, $"{operationName} {request.Method} {request.RequestUri}", timeLimit, quiet).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new Exchange(request, correlationId, host, response: null, failure: ex, answer: EndpointAnswer.ForFailure(ex));
            }

            var answer = await EndpointAnswer.ForResponseAsync(response, correlationId).ConfigureAwait(false);
            return new Exchange(request, correlationId, host, response, failure: null, answer: answer);
        }

        /// <summary>
        /// Sends through the shared client and logs a transport failure with its exception chain.
        /// A failure caused by a rejected server certificate is rethrown as
        /// <see cref="BackendServerCertificateException"/>: callers log and record
        /// <c>ex.Message</c>, so the retry lines, the final registration line and the failed-run
        /// record name who issued the certificate instead of a generic send error.
        /// </summary>
        /// <param name="timeLimit">Null = the client's own timeout.</param>
        /// <param name="quiet">The chain of a failure goes to Debug: the caller handles it.</param>
        private async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, string operation, TimeSpan? timeLimit = null, bool quiet = false)
        {
            var host = request.RequestUri?.Host;
            try
            {
                return timeLimit.HasValue
                    ? await BoundedHttpSend.SendWithinAsync(_httpClient, request, timeLimit.Value, EndpointProbeAbortGrace).ConfigureAwait(false)
                    : await _httpClient.SendAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var rejection = _serverCertificates?.RejectionBehind(ex, host);
                var finding = rejection?.Describe(host ?? "(unknown host)");
                LogTransportFailure(operation, ex, finding, quiet);
                if (finding != null)
                    throw new BackendServerCertificateException(finding, ex, rejection);
                throw;
            }
        }

        /// <summary>
        /// Walks the inner-exception chain of a transport failure and logs every link with
        /// type, message, and (for <see cref="System.Net.WebException"/>) the
        /// <see cref="System.Net.WebException.Status"/> code. The status code distinguishes
        /// TLS-layer failures (<c>SecureChannelFailure</c>) from network/timeout/DNS failures
        /// — useful for any future transport-failure investigation, not just the TPM-PSS one
        /// this was originally added for. <paramref name="finding"/>, when the cause is known,
        /// closes the block.
        /// </summary>
        private void LogTransportFailure(string operation, Exception ex, string finding, bool quiet = false)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine($"{operation} — transport failure exception chain:");
                var current = ex;
                int depth = 0;
                while (current != null)
                {
                    sb.AppendLine($"  [{depth}] {current.GetType().FullName}: {current.Message}");
                    if (current is System.Net.WebException we)
                    {
                        sb.AppendLine($"       WebException.Status = {we.Status}");
                    }
                    if (current is System.ComponentModel.Win32Exception win32)
                    {
                        sb.AppendLine($"       NativeErrorCode = {TransportErrorCodes.Hex(win32.NativeErrorCode)}");
                    }
                    current = current.InnerException;
                    depth++;
                }
                if (finding != null)
                {
                    sb.AppendLine($"  => {finding}");
                }
                if (quiet) _logger?.Debug(sb.ToString());
                else _logger?.Error(sb.ToString());
            }
            catch
            {
                // Diagnostic logging must never mask the original exception.
            }
        }

        /// <summary>
        /// Throws <see cref="BackendAuthException"/> for 401/403 responses so callers can
        /// distinguish authentication failures from transient server errors.
        /// <para>
        /// Only a response that echoes this request's <c>X-Correlation-ID</c> is the backend's
        /// verdict (<see cref="ResponseOriginClassifier"/>). Anything else never came from the
        /// backend's auth layer: the platform page of a stopped app (field case 2026-08-09: a
        /// pre-cutover build pointed at a retired Function App), or the platform's "Client
        /// Certificate Required" page / a proxy page when TLS inspection on the network path
        /// strips the device certificate. Reporting those as "device is not authorized" sends
        /// troubleshooting down the wrong path, so each origin gets its own message and the
        /// exception carries the classification.
        /// </para>
        /// </summary>
        private async Task ThrowOnAuthFailureAsync(HttpResponseMessage response, string correlationId, string host)
        {
            if (!IsAuthFailureStatus(response.StatusCode))
                return;

            var statusCode = (int)response.StatusCode;
            var statusText = $"{statusCode} {response.StatusCode}";
            var body = await ResponseOriginClassifier.ReadBodyPrefixAsync(response).ConfigureAwait(false);
            var classification = ResponseOriginClassifier.Classify(
                response, correlationId, body, _serverCertificates?.IssuerFor(host), host);

            if (classification.Origin != ResponseOrigin.Backend)
            {
                throw new BackendAuthException(
                    DescribeNonBackendAnswer(response, statusText, classification),
                    statusCode,
                    classification: classification);
            }

            // Backend JSON bodies may carry a machine-readable errorCode (Shared
            // Constants.AgentErrorCodes) that tells the caller how to react — e.g.
            // session_owner_mismatch → rotate the session id instead of treating this as a
            // certificate rejection — and the envelope's code (Constants.ApiErrorCodes), of which
            // only TenantGraphAccessLost changes the reaction. Absent/unparseable → null.
            var apiCode = TryExtractStringField(body, "code");
            var message = IsTenantGraphAccessLost(statusCode, classification, apiCode)
                ? $"Backend returned {statusText} ({apiCode}): the tenant's access to Microsoft Graph is lost, " +
                  "so no device can be validated until a tenant admin restores the consent."
                : $"Backend returned {statusText}. " +
                  "The device is not authorized. Check client certificate and Autopilot device validation.";
            throw new BackendAuthException(
                message,
                statusCode,
                errorCode: TryExtractErrorCode(body),
                classification: classification,
                apiCode: apiCode);
        }

        /// <summary>
        /// The backend's verdict that the tenant's Graph access is confirmed lost: a 403 the backend
        /// authored (correlation echo) with the envelope code <c>TenantGraphAccessLost</c>. No device
        /// of the tenant can be validated, so the caller ends monitoring instead of retrying. Shared
        /// by the RPC paths here and the telemetry upload.
        /// </summary>
        internal static bool IsTenantGraphAccessLost(int statusCode, ResponseClassification classification, string apiCode)
            => statusCode == (int)HttpStatusCode.Forbidden
               && classification != null
               && classification.Origin == ResponseOrigin.Backend
               && string.Equals(apiCode, Constants.ApiErrorCodes.TenantGraphAccessLost, StringComparison.Ordinal);

        /// <summary>
        /// Message for a 401/403 the backend did not author. The cause leads because
        /// <c>RegistrationFailureSummary.LastError</c> keeps only 256 characters; HTML answers
        /// keep the phrase "HTML platform error page" plus the page title (ANALYZE-NET-001 matches both).
        /// </summary>
        private static string DescribeNonBackendAnswer(HttpResponseMessage response, string statusText, ResponseClassification classification)
        {
            var host = response.RequestMessage?.RequestUri?.Host ?? "(unknown host)";
            var titleText = classification.PageTitle != null ? $" (\"{classification.PageTitle}\")" : string.Empty;
            var htmlPage = $"an HTML platform error page{titleText}";

            if (classification.Origin == ResponseOrigin.PlatformStopped)
            {
                return $"Backend returned {statusText} with {(classification.IsHtml ? htmlPage : "a platform error page")} from '{host}'. " +
                       "This response did not come from the Autopilot Monitor backend — the endpoint appears stopped or retired. " +
                       "This is NOT a device-authorization failure; an outdated agent build pointing at a stale ApiBaseUrl " +
                       "is the most likely cause.";
            }

            var cause = classification.ForeignReason == ResponseClassification.ClientCertificateRequired
                ? "The device certificate did not reach the backend (TLS inspection or a proxy on the network path)"
                : "Something on the network path answered instead of the backend (TLS inspection, a proxy or a security gateway)";
            var answer = classification.IsHtml ? htmlPage : "a response without the backend's correlation echo";
            return $"{cause}: {statusText} from '{host}' was {answer}. This is NOT a device-authorization failure.";
        }

        private static bool IsAuthFailureStatus(HttpStatusCode statusCode) =>
            statusCode == HttpStatusCode.Unauthorized || statusCode == HttpStatusCode.Forbidden;

        /// <summary>
        /// Throws <see cref="BackendRefusalException"/> for a 409 whose JSON body carries a
        /// machine-readable <c>errorCode</c> — register-session answers
        /// <c>session_owner_mismatch</c> when another tenant claimed the session id, which no retry
        /// can clear but a session rotation can. A 409 without a code falls through to
        /// <c>EnsureSuccessStatusCode</c> as before.
        /// </summary>
        private static async Task ThrowOnCodedConflictAsync(HttpResponseMessage response)
        {
            if (response.StatusCode != System.Net.HttpStatusCode.Conflict)
                return;

            string body = null;
            try
            {
                body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            catch
            {
                // No body, no code — the generic 409 handling applies.
            }

            var errorCode = TryExtractErrorCode(body);
            if (errorCode == null)
                return;

            throw new BackendRefusalException(
                $"Backend returned 409 Conflict with error code {errorCode}.",
                (int)response.StatusCode,
                errorCode);
        }

        /// <summary>
        /// Throws <see cref="BackendSessionGoneException"/> for a 410 the backend answered: the
        /// session was deleted or is being deleted. Only a response that echoes this request's
        /// <c>X-Correlation-ID</c> counts — the caller ends monitoring on it, so a 410 from the
        /// network path stays an ordinary failure (<c>EnsureSuccessStatusCode</c>) and is retried.
        /// </summary>
        private static void ThrowOnSessionGone(HttpResponseMessage response, string correlationId)
        {
            if (response.StatusCode != HttpStatusCode.Gone)
                return;
            if (!ResponseOriginClassifier.EchoesCorrelationId(response, correlationId))
                return;

            throw new BackendSessionGoneException(
                "Backend returned 410 Gone: the session was deleted or is being deleted.",
                (int)response.StatusCode);
        }

        /// <summary>
        /// Pulls <c>errorCode</c> out of a backend JSON error body. Tolerant: any parse failure
        /// or a non-string value yields null, never an exception.
        /// </summary>
        internal static string TryExtractErrorCode(string body)
            => TryExtractStringField(body, "errorCode", "ErrorCode");

        /// <summary>
        /// The first of <paramref name="names"/> that a backend JSON body carries as a non-empty
        /// string, trimmed. Tolerant: any parse failure or a non-string value yields null.
        /// </summary>
        internal static string TryExtractStringField(string body, params string[] names)
        {
            if (string.IsNullOrWhiteSpace(body) || body.TrimStart()[0] != '{')
                return null;
            try
            {
                var obj = Newtonsoft.Json.Linq.JObject.Parse(body);
                foreach (var name in names)
                {
                    var token = obj[name];
                    if (token == null)
                        continue;
                    if (token.Type != Newtonsoft.Json.Linq.JTokenType.String)
                        return null;
                    var value = (string)token;
                    return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Adds device / version / bootstrap-token security headers and returns the request's
        /// correlation id. Client certificate is sent at the TLS layer via the externally-supplied
        /// HttpClient's HttpClientHandler.
        /// </summary>
        private string AddSecurityHeaders(HttpRequestMessage request)
        {
            // Per-request correlation id for end-to-end tracing (mirrors BackendTelemetryUploader).
            // The backend's CorrelationIdMiddleware reads X-Correlation-ID; without it the backend
            // mints a fresh id per inbound request and agent↔backend calls cannot be tied together.
            // Generated per request so each attempt (e.g. config-fetch 503 retries) is independently
            // traceable — and so the echo on a 401/403 proves which request the backend answered.
            var correlationId = Guid.NewGuid().ToString("N");
            request.Headers.Add(ResponseOriginClassifier.CorrelationIdHeader, correlationId);
            _logger?.Debug($"BackendApiClient: {request.Method} {request.RequestUri?.Host}{request.RequestUri?.AbsolutePath} (corr={correlationId})");

            if (_useBootstrapTokenAuth && !string.IsNullOrEmpty(_bootstrapToken))
                request.Headers.Add("X-Bootstrap-Token", _bootstrapToken);

            if (!string.IsNullOrEmpty(_manufacturer))
                request.Headers.Add("X-Device-Manufacturer", _manufacturer);
            if (!string.IsNullOrEmpty(_model))
                request.Headers.Add("X-Device-Model", _model);
            if (!string.IsNullOrEmpty(_serialNumber))
                request.Headers.Add("X-Device-SerialNumber", _serialNumber);
            if (!string.IsNullOrEmpty(_agentVersion))
                request.Headers.Add("X-Agent-Version", _agentVersion);

            return correlationId;
        }

        public void Dispose()
        {
            _httpClient?.Dispose();
        }
    }

    /// <summary>
    /// Thrown for a 401 or 403. <see cref="Origin"/> says who answered: the backend (the device is
    /// not authorized), the platform page of a stopped app (<see cref="EndpointUnavailable"/>), or
    /// something on the network path (<see cref="IsForeignResponse"/>) — the last two say nothing
    /// about this device's authorization.
    /// </summary>
    public class BackendAuthException : Exception
    {
        /// <summary>
        /// HTTP status code of the response (401 or 403).
        /// Used by the DistressReporter to classify the failure type.
        /// </summary>
        public int StatusCode { get; }

        /// <summary>Classification and evidence of the response; <see cref="ResponseOrigin.Backend"/> when constructed without one.</summary>
        public ResponseClassification Classification { get; }

        public ResponseOrigin Origin => Classification.Origin;

        /// <summary>
        /// True only for the platform page of a stopped app: the endpoint itself is down. Counts
        /// toward the auth shutdown like a backend rejection, without a distress report.
        /// </summary>
        public bool EndpointUnavailable => Origin == ResponseOrigin.PlatformStopped;

        /// <summary>
        /// True when something other than the backend answered (the platform's "Client Certificate
        /// Required" page, a proxy page): the device certificate did not reach the backend. Never
        /// counts as an authentication failure.
        /// </summary>
        public bool IsForeignResponse => Origin == ResponseOrigin.Foreign;

        /// <summary>
        /// Machine-readable code from the backend's JSON error body (see Shared
        /// <c>Constants.AgentErrorCodes</c>), or null when the body carried none.
        /// </summary>
        public string ErrorCode { get; }

        /// <summary>The <c>code</c> of the backend's error envelope (Shared <c>Constants.ApiErrorCodes</c>), or null.</summary>
        public string ApiCode { get; }

        /// <summary>
        /// The backend refused because the tenant's Graph access is confirmed lost
        /// (<see cref="BackendApiClient.IsTenantGraphAccessLost"/>): not a verdict on this device,
        /// never fed to the auth-failure tracker; the caller ends monitoring.
        /// </summary>
        public bool IsTenantGraphAccessLost => BackendApiClient.IsTenantGraphAccessLost(StatusCode, Classification, ApiCode);

        public BackendAuthException(string message, int statusCode = 0, string errorCode = null, ResponseClassification classification = null, string apiCode = null) : base(message)
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
            ApiCode = apiCode;
            Classification = classification ?? ResponseClassification.ForBackend(statusCode);
        }
    }

    /// <summary>
    /// Thrown when a send failed because this device rejected the server certificate it was shown
    /// (<c>WebExceptionStatus.TrustFailure</c>). The message names the issuer and the reason. It
    /// is an <see cref="HttpRequestException"/> like the failure it wraps, so callers retry it as
    /// the transport failure it is; it says nothing about the device's authorization and does not
    /// count as an intercepted registration.
    /// </summary>
    public class BackendServerCertificateException : HttpRequestException
    {
        /// <summary>The certificate the handshake rejected.</summary>
        public ServerCertificateRejection Rejection { get; }

        public BackendServerCertificateException(string message, Exception inner, ServerCertificateRejection rejection)
            : base(message, inner)
        {
            Rejection = rejection;
        }
    }

    /// <summary>
    /// Thrown when the backend refuses a request on a non-auth status (409) with a machine-readable
    /// code from Shared <c>Constants.AgentErrorCodes</c>. Unlike <see cref="BackendAuthException"/>
    /// it says nothing about the device's authorization and must never feed the auth-failure tracker.
    /// </summary>
    public class BackendRefusalException : Exception
    {
        /// <summary>HTTP status code returned by the backend (409).</summary>
        public int StatusCode { get; }

        /// <summary>Machine-readable code from the backend's JSON body (never null).</summary>
        public string ErrorCode { get; }

        public BackendRefusalException(string message, int statusCode, string errorCode) : base(message)
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
        }
    }

    /// <summary>
    /// Thrown for a 410 Gone the backend answered: the session named in the request was deleted or
    /// is being deleted. No retry can clear it and it says nothing about the device's authorization.
    /// </summary>
    public class BackendSessionGoneException : Exception
    {
        /// <summary>HTTP status code returned by the backend (410).</summary>
        public int StatusCode { get; }

        public BackendSessionGoneException(string message, int statusCode) : base(message)
        {
            StatusCode = statusCode;
        }
    }
}

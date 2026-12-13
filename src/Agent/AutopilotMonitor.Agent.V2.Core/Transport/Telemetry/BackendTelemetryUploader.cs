#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AutopilotMonitor.Agent.V2.Core.Transport.Telemetry
{
    /// <summary>
    /// Produktions-<see cref="IBackendTelemetryUploader"/>. Plan §2.7a / §4.x M4.4.2.
    /// <para>
    /// HTTP-Skelett gegen <c>POST /api/agent/telemetry</c>. Sendet einen Batch von
    /// <see cref="TelemetryItem"/>s als JSON-Array; Backend routet pro Item nach
    /// <see cref="TelemetryItemKind"/> in die Ziel-Tabelle (Events / Signals /
    /// DecisionTransitions) und dedupliziert via (<c>PartitionKey</c>, <c>RowKey</c>).
    /// </para>
    /// <para>
    /// <b>Retry/Back-off</b> übernimmt <see cref="TelemetryUploadOrchestrator"/> (M4.1) — dieser
    /// Uploader macht genau einen HTTP-Call und mapped die Response auf
    /// <see cref="UploadResult"/>.
    /// </para>
    /// <para>
    /// <b>mTLS</b>: Client-Zertifikat wird über den vom Caller eingerichteten
    /// <see cref="HttpClient"/> (<see cref="HttpClientHandler.ClientCertificates"/>) gesendet —
    /// dieser Uploader ist cert-agnostisch. Tests injizieren einen <see cref="HttpClient"/>
    /// mit Fake-<see cref="HttpMessageHandler"/>.
    /// </para>
    /// </summary>
    public sealed class BackendTelemetryUploader : IBackendTelemetryUploader
    {
        private readonly HttpClient _httpClient;
        private readonly BackendEndpointSelector _endpoints;
        private readonly string _tenantId;
        private readonly string? _manufacturer;
        private readonly string? _model;
        private readonly string? _serialNumber;
        private readonly string? _bootstrapToken;
        // With the bootstrap token a batch goes to the token route: a token is never sent to a
        // certificate route.
        private readonly string _ingestPath;
        private readonly string? _agentVersion;
        private readonly AuthFailureTracker? _authFailureTracker;
        private readonly Logging.AgentLogger? _logger;
        private readonly ServerCertificateObserver? _serverCertificates;
        private readonly NetworkMetrics? _networkMetrics;
        private readonly ProxyObserver? _proxy;

        /// <summary>An uploader with a single address.</summary>
        /// <param name="serverCertificates">
        /// Observer installed on the <paramref name="httpClient"/>'s handler; its issuer becomes
        /// evidence on an intercepted upload. Null = no evidence.
        /// </param>
        /// <param name="networkMetrics">
        /// Counts 2xx answers without the correlation echo (<c>agent_metrics_snapshot</c>). Null = not counted.
        /// </param>
        /// <param name="proxy">
        /// Names the route in the failure lines and hears how each upload ended. Null = neither.
        /// </param>
        public BackendTelemetryUploader(
            HttpClient httpClient,
            string baseUrl,
            string tenantId,
            string? manufacturer = null,
            string? model = null,
            string? serialNumber = null,
            string? bootstrapToken = null,
            string? agentVersion = null,
            AuthFailureTracker? authFailureTracker = null,
            Logging.AgentLogger? logger = null,
            ServerCertificateObserver? serverCertificates = null,
            NetworkMetrics? networkMetrics = null,
            ProxyObserver? proxy = null)
            : this(
                httpClient,
                SingleEndpoint(httpClient, baseUrl),
                tenantId,
                manufacturer,
                model,
                serialNumber,
                bootstrapToken,
                agentVersion,
                authFailureTracker,
                logger,
                serverCertificates,
                networkMetrics,
                proxy)
        {
        }

        /// <param name="endpoints">
        /// The address of each upload: the one the process chose at start, and the fallback
        /// address from the moment a client moves the run there.
        /// </param>
        /// <param name="serverCertificates">
        /// Observer installed on the <paramref name="httpClient"/>'s handler; its issuer becomes
        /// evidence on an intercepted upload. Null = no evidence.
        /// </param>
        /// <param name="networkMetrics">
        /// Counts 2xx answers without the correlation echo (<c>agent_metrics_snapshot</c>). Null = not counted.
        /// </param>
        /// <param name="proxy">
        /// Names the route in the failure lines and hears how each upload ended. Null = neither.
        /// </param>
        public BackendTelemetryUploader(
            HttpClient httpClient,
            BackendEndpointSelector endpoints,
            string tenantId,
            string? manufacturer = null,
            string? model = null,
            string? serialNumber = null,
            string? bootstrapToken = null,
            string? agentVersion = null,
            AuthFailureTracker? authFailureTracker = null,
            Logging.AgentLogger? logger = null,
            ServerCertificateObserver? serverCertificates = null,
            NetworkMetrics? networkMetrics = null,
            ProxyObserver? proxy = null)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
            if (string.IsNullOrEmpty(tenantId)) throw new ArgumentException("TenantId is mandatory.", nameof(tenantId));

            _tenantId = tenantId;
            _manufacturer = manufacturer;
            _model = model;
            _serialNumber = serialNumber;
            _bootstrapToken = bootstrapToken;
            _ingestPath = string.IsNullOrEmpty(bootstrapToken)
                ? Constants.ApiEndpoints.IngestTelemetry
                : Constants.ApiEndpoints.BootstrapIngestTelemetry;
            _agentVersion = agentVersion;
            _authFailureTracker = authFailureTracker;
            _logger = logger;
            _serverCertificates = serverCertificates;
            _networkMetrics = networkMetrics;
            _proxy = proxy;
        }

        // Keeps the argument checks of the single-address constructor in their order.
        private static BackendEndpointSelector SingleEndpoint(HttpClient httpClient, string baseUrl)
        {
            if (httpClient == null) throw new ArgumentNullException(nameof(httpClient));
            if (string.IsNullOrEmpty(baseUrl)) throw new ArgumentException("BaseUrl is mandatory.", nameof(baseUrl));
            return new BackendEndpointSelector(baseUrl);
        }

        public async Task<UploadResult> UploadBatchAsync(
            IReadOnlyList<TelemetryItem> items,
            CancellationToken cancellationToken)
        {
            if (items == null) throw new ArgumentNullException(nameof(items));

            // Empty batch: no-op success. Avoids burning a round-trip when the spool pulls an
            // empty page (possible in race conditions after a concurrent drain succeeded).
            if (items.Count == 0) return UploadResult.Ok();

            // Bandwidth: the agent ships on low-bandwidth links (tethered 4G, remote OOBE),
            // so the body is gzip-compressed on the wire. ~70 % reduction for JSON-heavy
            // telemetry batches (matches legacy IngestEventsAsync). Response-side gzip is
            // handled transparently by HttpClientHandler.AutomaticDecompression in
            // MtlsHttpClientFactory — we only need to compress outbound here.
            var body = SerializeBatch(items);
            var compressedBody = CompressWithGzip(body);

            // While the run stands on the preferred address and has a fallback address, a batch
            // the backend did not answer there is no verdict: it stays transient, counted by no
            // failure tracker. Once the backend has not answered there for the outage time
            // (BackendEndpointSelector.NoteNoBackendAnswer) the same batch goes to the fallback
            // address. An answer of the backend there moves the run for good; anything else is
            // returned as it is, handled like every answer at that address.
            var baseUrl = _endpoints.Current;
            var first = await SendBatchAsync(
                baseUrl, items, compressedBody, _endpoints.CanFallBackFrom(baseUrl), cancellationToken).ConfigureAwait(false);
            if (first.Answer.BackendAnswered)
            {
                _endpoints.NoteBackendAnswer(baseUrl);
                return first.Result;
            }

            var fallbackUrl = _endpoints.NoteNoBackendAnswer(baseUrl);
            if (fallbackUrl == null) return first.Result;

            var second = await SendBatchAsync(
                fallbackUrl, items, compressedBody, noVerdictWithoutBackend: false, cancellationToken).ConfigureAwait(false);
            if (second.Answer.BackendAnswered)
                _endpoints.SwitchToFallbackMidRun(first.Answer.FailureReason!, first.Answer.Detail);
            return second.Result;
        }

        /// <summary>One send of a batch: what the caller gets, and what the send showed about the address.</summary>
        private readonly struct BatchSend
        {
            public BatchSend(UploadResult result, EndpointAnswer answer)
            {
                Result = result;
                Answer = answer;
            }

            public UploadResult Result { get; }
            public EndpointAnswer Answer { get; }
        }

        /// <param name="noVerdictWithoutBackend">
        /// A response the backend did not write is a transient failure, whatever its status.
        /// </param>
        private async Task<BatchSend> SendBatchAsync(
            string baseUrl,
            IReadOnlyList<TelemetryItem> items,
            byte[] compressedBody,
            bool noVerdictWithoutBackend,
            CancellationToken cancellationToken)
        {
            // Per-request correlation id for end-to-end tracing. The backend's
            // CorrelationIdMiddleware reads X-Correlation-ID; without it the backend mints a
            // fresh id per inbound request, so a single logical upload that fans out into
            // multiple backend executions cannot be tied back together. Generated per attempt
            // so a retry is a distinct, independently-traceable request — querying the backend
            // requests table grouped by this id reveals exactly how many executions one wire
            // request produced.
            var correlationId = Guid.NewGuid().ToString("N");

            // The send itself is mechanics (Trace); the success line below is the batch record
            // (Verbose). Failures (TIMEOUT/NETWORK/TRANSIENT/PERMANENT) stay on Warning/Error so
            // "why didn't my event arrive" surfaces at Info.
            _logger?.Trace(
                $"BackendTelemetryUploader: flushing {items.Count} item(s) (corr={correlationId}, bytes={compressedBody.Length}, firstId={items[0].TelemetryItemId}, lastId={items[items.Count - 1].TelemetryItemId}).");
            var sw = System.Diagnostics.Stopwatch.StartNew();

            using (var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + _ingestPath))
            {
                // Read before the send: the handler rewrites the request's URI to the target of a
                // redirect, and the observer keeps a certificate under the host the request was made for.
                var host = request.RequestUri?.Host;
                request.Content = new ByteArrayContent(compressedBody);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Content.Headers.ContentEncoding.Add("gzip");
                AddSecurityHeaders(request);
                request.Headers.Add(ResponseOriginClassifier.CorrelationIdHeader, correlationId);

                // P14: device-clock send time, one value per request. Lets the backend separate
                // spool delay (SentAt − OccurredUtc, both device frame) from device-vs-server
                // clock offset (ReceivedAt − SentAt) — indistinguishable without this header.
                // Stamped per attempt on purpose: a retry after backoff is a NEW send moment.
                request.Headers.Add("X-Send-Time-Utc", DateTime.UtcNow.ToString("O"));

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Caller-initiated cancellation — propagate; the orchestrator's drain
                    // loop will stop entirely rather than schedule a retry.
                    throw;
                }
                catch (TaskCanceledException ex)
                {
                    sw.Stop();
                    _logger?.Warning($"BackendTelemetryUploader: ingest TIMEOUT after {sw.ElapsedMilliseconds}ms (corr={correlationId}, items={items.Count}{RouteSuffix()}): {ex.Message}");
                    _proxy?.OnSendFailed(sw.Elapsed);
                    // HttpClient timeout (not caller cancellation) surfaces as TaskCanceledException
                    // with cancellationToken.IsCancellationRequested == false.
                    return new BatchSend(UploadResult.Transient($"timeout: {ex.Message}"), EndpointAnswer.ForFailure(ex));
                }
                catch (HttpRequestException ex)
                {
                    sw.Stop();
                    // A rejected server certificate is named with its issuer; every other failure
                    // keeps the status and native code.
                    var cause = _serverCertificates?.RejectionBehind(ex, host)?.Describe(host ?? "(unknown host)")
                        ?? TransportErrorCodes.DescribeSendFailure(ex);
                    _logger?.Warning($"BackendTelemetryUploader: ingest NETWORK fail after {sw.ElapsedMilliseconds}ms (corr={correlationId}, items={items.Count}{RouteSuffix()}): {cause}");
                    _proxy?.OnSendFailed(sw.Elapsed);
                    // DNS failure, socket error, etc. — network-layer is retryable.
                    return new BatchSend(UploadResult.Transient($"network: {cause}"), EndpointAnswer.ForFailure(ex, cause));
                }

                using (response)
                {
                    var answer = await EndpointAnswer.ForResponseAsync(response, correlationId).ConfigureAwait(false);
                    if (noVerdictWithoutBackend && !answer.BackendAnswered)
                    {
                        sw.Stop();
                        // The issuer is the evidence for TLS inspection, as in the INTERCEPTED line.
                        _logger?.Warning(
                            $"BackendTelemetryUploader: ingest UNANSWERED by the backend after {sw.ElapsedMilliseconds}ms " +
                            $"(corr={correlationId}, items={items.Count}, host={host}, " +
                            $"serverCertIssuer=\"{_serverCertificates?.IssuerFor(host) ?? "(unknown)"}\"{RouteSuffix()}): " +
                            $"{answer.FailureReason}: {answer.Detail}");
                        _proxy?.OnSendFailed(sw.Elapsed);
                        return new BatchSend(
                            UploadResult.Transient($"no answer of the backend: {answer.Detail} ({answer.FailureReason})"), answer);
                    }

                    var result = await MapResponseAsync(response, correlationId, host).ConfigureAwait(false);
                    sw.Stop();

                    if (result.Success)
                    {
                        _logger?.Verbose($"BackendTelemetryUploader: ingest OK (corr={correlationId}, items={items.Count}, firstId={items[0].TelemetryItemId}, lastId={items[items.Count - 1].TelemetryItemId}, bytes={compressedBody.Length}, durationMs={sw.ElapsedMilliseconds}, status={(int)response.StatusCode}).");
                        _proxy?.OnSendSucceeded();
                    }
                    else if (result.IsTransient)
                    {
                        _logger?.Warning($"BackendTelemetryUploader: ingest TRANSIENT (corr={correlationId}, items={items.Count}, durationMs={sw.ElapsedMilliseconds}, status={(int)response.StatusCode}): {result.ErrorReason}");
                    }
                    else if (result.Interception != null)
                    {
                        // The whole page finding instead of a body excerpt: the 200-character
                        // excerpt used to end before the "Client Certificate Required" text.
                        var interception = result.Interception;
                        _logger?.Warning(
                            $"BackendTelemetryUploader: ingest INTERCEPTED — the answer did not come from the backend " +
                            $"(corr={correlationId}, items={items.Count}, durationMs={sw.ElapsedMilliseconds}, status={interception.StatusCode}, " +
                            $"reason={interception.ForeignReason}, host={interception.ServerHost ?? "(unknown)"}, " +
                            $"pageTitle=\"{interception.PageTitle ?? "(none)"}\", " +
                            $"serverCertIssuer=\"{interception.ServerCertIssuer ?? "(unknown)"}\"{RouteSuffix()}).");
                        _proxy?.OnSendFailed(sw.Elapsed);
                    }
                    else if (result.IsSessionGone)
                    {
                        _logger?.Error($"BackendTelemetryUploader: ingest rejected — backend no longer knows this session (corr={correlationId}, items={items.Count}, durationMs={sw.ElapsedMilliseconds}, status={(int)response.StatusCode}): {result.ErrorReason}");
                    }
                    else if (result.IsTenantGraphAccessLost)
                    {
                        // The termination path logs the Warning; this is the request's detail.
                        _logger?.Debug($"BackendTelemetryUploader: ingest refused — the tenant's Graph access is lost (corr={correlationId}, items={items.Count}, durationMs={sw.ElapsedMilliseconds}): {result.ErrorReason}");
                    }
                    else
                    {
                        _logger?.Error($"BackendTelemetryUploader: ingest PERMANENT fail (corr={correlationId}, items={items.Count}, durationMs={sw.ElapsedMilliseconds}, status={(int)response.StatusCode}): {result.ErrorReason}");
                    }

                    return new BatchSend(result, answer);
                }
            }
        }

        private string RouteSuffix() => _proxy == null ? string.Empty : $", route={_proxy.RouteText()}";

        private async Task<UploadResult> MapResponseAsync(HttpResponseMessage response, string correlationId, string? host)
        {
            var statusCode = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                // Auth was accepted — reset the consecutive-failure counter so a transient
                // backend hiccup does not eventually shut the agent down.
                _authFailureTracker?.RecordSuccess();

                // A 2xx without the backend's correlation echo may be a block page served with 200.
                // Counted only (agent_metrics_snapshot) and still a success: whether every real
                // backend 2xx carries the echo is measured before anything is ever enforced on it.
                if (!ResponseOriginClassifier.EchoesCorrelationId(response, correlationId))
                    _networkMetrics?.RecordOkWithoutEcho();

                // M4.6.ε — parse backend-to-agent control signals from the 2xx response body.
                // Body is best-effort JSON; anything unparseable degrades cleanly to plain Ok().
                return await TryReadControlSignalsAsync(response).ConfigureAwait(false);
            }

            var body = await ResponseOriginClassifier.ReadBodyPrefixAsync(response).ConfigureAwait(false);
            var reason = string.IsNullOrEmpty(body) ? string.Empty : (body!.Length <= 200 ? body : body.Substring(0, 200));
            var shortReason = $"http {statusCode}{(string.IsNullOrEmpty(reason) ? string.Empty : ": " + reason)}";

            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:       // 401
                case HttpStatusCode.Forbidden:          // 403
                {
                    // Feed the central tracker so the agent can shut down after MaxAuthFailures
                    // instead of retrying a permanently-revoked certificate forever. It counts only
                    // what the backend (or the platform page of a stopped endpoint) answered; an
                    // answer from the network path is reported once and never counted.
                    var classification = ResponseOriginClassifier.Classify(
                        response, correlationId, body, _serverCertificates?.IssuerFor(host), host);
                    // The tenant's Graph access is confirmed lost: no verdict on this device, so
                    // not counted — the session ends through its own path.
                    if (BackendApiClient.IsTenantGraphAccessLost(
                            statusCode, classification, BackendApiClient.TryExtractStringField(body, "code")))
                        return UploadResult.TenantGraphAccessLost($"tenant graph access lost: {shortReason}");
                    _authFailureTracker?.RecordFailure(statusCode, "agent/telemetry", classification);
                    return classification.IsForeign
                        ? UploadResult.Intercepted($"intercepted: http {statusCode} ({classification.ForeignReason})", classification)
                        : UploadResult.Unauthorized($"unauthorized: {shortReason}");
                }

                case HttpStatusCode.RequestTimeout:     // 408
                case (HttpStatusCode)429:               // TooManyRequests — enum available net48 SP1+, cast for safety
                    return UploadResult.Transient(shortReason);

                case HttpStatusCode.RequestEntityTooLarge: // 413 — the data is fine, only the batch
                    return UploadResult.TooLarge(shortReason); // size is wrong → split & retry (P1).

                case HttpStatusCode.Gone:                  // 410 — the backend no longer knows this session.
                    // Decided BEFORE the poison-body check: a poison body on 410 would make the
                    // drain drop items and emit telemetry_upload_poisoned, which the backend
                    // rejects with 410 again — an emit/reject loop for a session that is over.
                    return UploadResult.SessionGone($"session gone: {shortReason}");
            }

            if (statusCode >= 500 && statusCode <= 599) return UploadResult.Transient(shortReason);

            if (statusCode >= 400 && statusCode <= 499)
            {
                // P1: an explicit item-level poison signal in the 4xx body is the ONLY thing that
                // authorises a discard ({ "poison": true, "rejectedRowKeys": [...] }). Absent that,
                // an unknown permanent 4xx (400 contract bug / 404 route mismatch / tenant-validation)
                // means only THIS request was rejected — we RETAIN the batch (cursor stays) and let
                // the drain block + report rather than discard good data on a guessed status code.
                var poison = await TryReadPoisonSignalAsync(response).ConfigureAwait(false);
                if (poison != null) return poison;
                return UploadResult.Permanent(shortReason);
            }

            // Unexpected range (1xx, 3xx). Treat as transient — orchestrator retries and logs.
            return UploadResult.Transient(shortReason);
        }

        /// <summary>
        /// M4.6.ε — parse backend-to-agent control signals from a 2xx batch-response body. Fields
        /// are <b>optional</b>: an empty body or a body without any of these fields is treated as
        /// a plain <see cref="UploadResult.Ok"/>. Parse failures are logged into the response
        /// surface as a plain <c>Ok</c> — we never fail an upload over a malformed response body.
        /// <para>
        /// Recognised field names (case-insensitive, PascalCase and camelCase both accepted to
        /// match Legacy <c>IngestEventsResponse</c> and a future M5 batch response):
        /// <c>deviceBlocked</c> (bool), <c>unblockAt</c> (ISO-8601 UTC), <c>deviceKillSignal</c>
        /// (bool), <c>adminAction</c> (string), <c>actions</c> (<see cref="ServerAction"/>[]).
        /// </para>
        /// </summary>
        private static async Task<UploadResult> TryReadControlSignalsAsync(HttpResponseMessage response)
        {
            string body;
            try { body = await response.Content.ReadAsStringAsync().ConfigureAwait(false); }
            catch { return UploadResult.Ok(); }

            if (string.IsNullOrWhiteSpace(body)) return UploadResult.Ok();

            JObject? root;
            try { root = JObject.Parse(body); }
            catch { return UploadResult.Ok(); }
            if (root == null) return UploadResult.Ok();

            var deviceBlocked = TryBool(root, "deviceBlocked", "DeviceBlocked") ?? false;
            var unblockAt = TryDateTime(root, "unblockAt", "UnblockAt");
            var deviceKillSignal = TryBool(root, "deviceKillSignal", "DeviceKillSignal") ?? false;
            var adminAction = TryString(root, "adminAction", "AdminAction");
            var actions = TryActions(root);

            var carriesSignal = deviceBlocked
                || unblockAt.HasValue
                || deviceKillSignal
                || !string.IsNullOrEmpty(adminAction)
                || (actions != null && actions.Count > 0);

            return carriesSignal
                ? UploadResult.OkWithSignals(
                    deviceBlocked: deviceBlocked,
                    unblockAt: unblockAt,
                    deviceKillSignal: deviceKillSignal,
                    adminAction: string.IsNullOrEmpty(adminAction) ? null : adminAction,
                    actions: actions)
                : UploadResult.Ok();
        }

        /// <summary>
        /// P1 — parse an EXPLICIT item-level poison signal from a 4xx response body:
        /// <c>{ "poison": true, "rejectedRowKeys": ["rk1", "rk2"], "reason": "..." }</c>.
        /// Returns <c>null</c> (→ caller falls back to retain) unless <c>poison == true</c> AND a
        /// non-empty <c>rejectedRowKeys</c> array is present — we never discard a whole batch on an
        /// underspecified signal, and we never infer poison from the status code alone.
        /// </summary>
        private static async Task<UploadResult?> TryReadPoisonSignalAsync(HttpResponseMessage response)
        {
            string body;
            try { body = await response.Content.ReadAsStringAsync().ConfigureAwait(false); }
            catch { return null; }
            if (string.IsNullOrWhiteSpace(body)) return null;

            JObject? root;
            try { root = JObject.Parse(body); }
            catch { return null; }
            if (root == null) return null;

            if ((TryBool(root, "poison", "Poison") ?? false) == false) return null;

            var rowKeys = TryStringArray(root, "rejectedRowKeys", "RejectedRowKeys");
            if (rowKeys == null || rowKeys.Count == 0) return null; // item-level only — no rowkeys → retain

            var reason = TryString(root, "reason", "Reason");
            return UploadResult.Poison(rowKeys, string.IsNullOrEmpty(reason) ? "backend_poison" : reason!);
        }

        private static IReadOnlyList<string>? TryStringArray(JObject root, params string[] names)
        {
            foreach (var n in names)
            {
                if (root.TryGetValue(n, StringComparison.OrdinalIgnoreCase, out var tok) && tok is JArray arr)
                {
                    var list = new List<string>(arr.Count);
                    foreach (var e in arr)
                    {
                        var s = e?.ToString();
                        if (!string.IsNullOrEmpty(s)) list.Add(s!);
                    }
                    return list;
                }
            }
            return null;
        }

        private static bool? TryBool(JObject root, params string[] names)
        {
            foreach (var n in names)
            {
                var tok = root[n];
                if (tok == null) continue;
                if (tok.Type == JTokenType.Boolean) return tok.Value<bool>();
                if (tok.Type == JTokenType.String && bool.TryParse(tok.Value<string>(), out var parsed)) return parsed;
            }
            return null;
        }

        private static string? TryString(JObject root, params string[] names)
        {
            foreach (var n in names)
            {
                var tok = root[n];
                if (tok == null) continue;
                if (tok.Type == JTokenType.String) return tok.Value<string>();
            }
            return null;
        }

        private static DateTime? TryDateTime(JObject root, params string[] names)
        {
            foreach (var n in names)
            {
                var tok = root[n];
                if (tok == null) continue;
                if (tok.Type == JTokenType.Date)
                {
                    var v = tok.Value<DateTime>();
                    return v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime();
                }
                if (tok.Type == JTokenType.String)
                {
                    var raw = tok.Value<string>();
                    if (DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
                        return parsed.Kind == DateTimeKind.Utc ? parsed : parsed.ToUniversalTime();
                }
            }
            return null;
        }

        private static System.Collections.Generic.List<ServerAction>? TryActions(JObject root)
        {
            var tok = root["actions"] ?? root["Actions"];
            if (tok == null || tok.Type != JTokenType.Array) return null;

            try
            {
                var list = tok.ToObject<System.Collections.Generic.List<ServerAction>>();
                return list == null || list.Count == 0 ? null : list;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The batch body: a JSON array of <see cref="TelemetryItemDto"/> — the Shared class the
        /// ingest deserialises — with Newtonsoft defaults (PascalCase, ISO-8601 UTC, Kind by name).
        /// Internal so <c>TelemetryWireContractTests</c> can freeze the real output as a fixture.
        /// </summary>
        internal static string SerializeBatch(IReadOnlyList<TelemetryItem> items)
        {
            var wire = new TelemetryItemDto[items.Count];
            for (var i = 0; i < items.Count; i++) wire[i] = items[i].ToWire();
            return JsonConvert.SerializeObject(wire, Formatting.None);
        }

        private static byte[] CompressWithGzip(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionMode.Compress))
                {
                    gzip.Write(bytes, 0, bytes.Length);
                }
                return output.ToArray();
            }
        }

        private void AddSecurityHeaders(HttpRequestMessage request)
        {
            // X-Tenant-Id lets the backend run auth checks before parsing the body.
            request.Headers.Add("X-Tenant-Id", _tenantId);

            // Hardware headers for whitelist/Autopilot validation.
            if (!string.IsNullOrEmpty(_manufacturer)) request.Headers.Add("X-Device-Manufacturer", _manufacturer);
            if (!string.IsNullOrEmpty(_model)) request.Headers.Add("X-Device-Model", _model);
            if (!string.IsNullOrEmpty(_serialNumber)) request.Headers.Add("X-Device-SerialNumber", _serialNumber);

            // Bootstrap token auth for pre-MDM agents (cert-less OOBE phase).
            if (!string.IsNullOrEmpty(_bootstrapToken)) request.Headers.Add("X-Bootstrap-Token", _bootstrapToken);

            // Agent version for version-based kill-switch + server-side diagnostics.
            if (!string.IsNullOrEmpty(_agentVersion)) request.Headers.Add("X-Agent-Version", _agentVersion);
        }
    }
}

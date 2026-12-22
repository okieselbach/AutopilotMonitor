using System.Linq;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services.Ime;
using AutopilotMonitor.Functions.Services.Notifications;
using AutopilotMonitor.Functions.Services.Vulnerability;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Event-processing pipeline for the <c>/api/agent/telemetry</c> endpoint — since the
    /// removal of the legacy V1 NDJSON endpoint (<c>/api/agent/ingest</c>) the <b>single</b>
    /// pipeline behind agent event ingest: rule engine, app-install aggregation, SignalR,
    /// vulnerability correlation, webhooks, SLA breach evaluation, AdminAction detection,
    /// ServerAction delivery.
    /// <para>
    /// Split across partials for readability — this file owns the orchestrator (ctor + DI +
    /// <see cref="ProcessEventsAsync"/>); thematic helpers live in siblings:
    /// <c>.Classification.cs</c> (<c>ClassifyEvents</c>, <c>IsPeriodicOrStallEvent</c>,
    /// <c>UpdateSessionStatusAsync</c>), <c>.Notifications.cs</c>
    /// (<c>SendWebhookNotificationsAsync</c>, <c>BuildSignalRMessages</c>),
    /// <c>.RuleStats.cs</c> (<c>RecordGatherRuleStatsAsync</c>), <c>.AppInstall.cs</c>
    /// (<c>AggregateAppInstallEvent</c>).
    /// </para>
    /// </summary>
    public sealed partial class EventIngestProcessor
    {
        private readonly ILogger<EventIngestProcessor> _logger;
        private readonly ISessionRepository _sessionRepo;
        private readonly IMetricsRepository _metricsRepo;
        private readonly TenantConfigurationService _configService;
        private readonly GatherRuleService _gatherRuleService;
        private readonly INotificationDispatchProducer _notificationProducer;
        private readonly OpsEventService _opsEventService;
        private readonly SlaBreachEvaluationService _slaBreachService;
        private readonly TelemetryClient _telemetryClient;
        private readonly AutopilotMonitor.Functions.Services.Analyze.IAnalyzeOnEnrollmentEndProducer _analyzeProducer;
        private readonly AutopilotMonitor.Functions.Services.Analyze.InterimTriggerRegistry _interimTriggerRegistry;
        private readonly IVulnerabilityCorrelateProducer _vulnProducer;
        private readonly Ime.IImeMsiArchiveProducer _imeMsiArchiveProducer;
        private readonly IConfiguration _configuration;
        private readonly Ime.ImePatternHealthService _imePatternHealth;
        private readonly Push.IPushSessionWatchNotifier? _pushWatchNotifier;

        /// <summary>App setting kill switch: set to "true" to skip the CMTrace skew tripwire entirely. Fail-open — the tripwire only notifies, it never mutates data.</summary>
        internal const string CmTraceSkewTripwireKillSwitchSetting = "CmTraceSkewTripwireDisabled";

        public EventIngestProcessor(
            ILogger<EventIngestProcessor> logger,
            ISessionRepository sessionRepo,
            IMetricsRepository metricsRepo,
            TenantConfigurationService configService,
            GatherRuleService gatherRuleService,
            INotificationDispatchProducer notificationProducer,
            OpsEventService opsEventService,
            SlaBreachEvaluationService slaBreachService,
            TelemetryClient telemetryClient,
            AutopilotMonitor.Functions.Services.Analyze.IAnalyzeOnEnrollmentEndProducer analyzeProducer,
            AutopilotMonitor.Functions.Services.Analyze.InterimTriggerRegistry interimTriggerRegistry,
            IVulnerabilityCorrelateProducer vulnProducer,
            Ime.IImeMsiArchiveProducer imeMsiArchiveProducer,
            IConfiguration configuration,
            Ime.ImePatternHealthService imePatternHealth,
            Push.IPushSessionWatchNotifier? pushWatchNotifier = null)
        {
            _pushWatchNotifier = pushWatchNotifier;
            _imePatternHealth = imePatternHealth;
            _logger = logger;
            _sessionRepo = sessionRepo;
            _metricsRepo = metricsRepo;
            _configService = configService;
            _gatherRuleService = gatherRuleService;
            _notificationProducer = notificationProducer;
            _opsEventService = opsEventService;
            _slaBreachService = slaBreachService;
            _telemetryClient = telemetryClient;
            _analyzeProducer = analyzeProducer;
            _interimTriggerRegistry = interimTriggerRegistry;
            _vulnProducer = vulnProducer;
            _imeMsiArchiveProducer = imeMsiArchiveProducer;
            _configuration = configuration;
        }

        /// <summary>
        /// Runs the full event-processing pipeline on an already-parsed batch, starting at
        /// timestamp sanitation (security checks, device/version kill-switches, body parse
        /// and tenant-mismatch check are the caller's responsibility — the function does
        /// them before it even knows the item is an Event).
        /// </summary>
        /// <param name="request">Parsed event batch (single session).</param>
        /// <param name="validation">Security validation result of the carrying HTTP request.</param>
        /// <param name="preFetchedStatus">Session status from a read the caller already performed
        /// just before this call (V2 passes the deletion-guard row's status). Used only as a
        /// point-read saver on paths that tolerate a few-ms-old snapshot; null → read on demand.</param>
        public async Task<EventIngestResult> ProcessEventsAsync(
            IngestEventsRequest request,
            SecurityValidationResult validation,
            SessionStatus? preFetchedStatus = null)
        {
            var sessionPrefix = $"[Session: {request.SessionId.Substring(0, Math.Min(8, request.SessionId.Length))}]";
            _logger.LogInformation(
                "{SessionPrefix} IngestTelemetry→EventProcessor: {Count} events (Device: {Cert}, Hardware: {Mfg} {Model}, Rate: {InWindow}/{MaxReq})",
                sessionPrefix, request.Events.Count,
                validation.CertificateThumbprint,
                validation.Manufacturer,
                validation.Model,
                validation.RateLimitResult?.RequestsInWindow,
                validation.RateLimitResult?.MaxRequests);

            var receivedAt = DateTime.UtcNow;
            StampServerFields(request.Events, request.TenantId, request.SessionId, receivedAt, request.SentAt);
            SanitizeEventTimestamps(request.Events, receivedAt, _logger);

            var storedEvents = await _sessionRepo.StoreEventsBatchAsync(request.Events);
            int processedCount = storedEvents.Count;

            var indexTenantId = request.TenantId;
            var indexSessionId = request.SessionId;
            var indexEvents = storedEvents.ToList();
            _ = _sessionRepo.UpsertDeviceSnapshotAsync(indexTenantId, indexSessionId, indexEvents)
                .ContinueWith(t => _logger.LogWarning(t.Exception?.InnerException,
                    "Device snapshot update failed (non-fatal)"), TaskContinuationOptions.OnlyOnFaulted);

            var imeVersionEvent = request.Events.FirstOrDefault(e =>
                e.EventType == "ime_agent_version" && e.Data?.ContainsKey("agentVersion") == true);
            if (imeVersionEvent != null)
            {
                var imeVersion = imeVersionEvent.Data!["agentVersion"]?.ToString();
                if (!string.IsNullOrEmpty(imeVersion))
                {
                    // Captured here (not inside the continuation) purely for clarity — the agent's
                    // CSP-registry enrichment; absent on agent builds before 2026-08-17.
                    string? msiDownloadUrl = null, msiMatchedBy = null;
                    if (imeVersionEvent.Data.TryGetValue("msiDownloadUrl", out var urlObj))
                        msiDownloadUrl = urlObj?.ToString();
                    if (imeVersionEvent.Data.TryGetValue("msiMatchedBy", out var matchedByObj))
                        msiMatchedBy = matchedByObj?.ToString();

                    // The GLOBAL version history counts a session once: only when the session's
                    // stored ImeAgentVersion actually changed does this batch become a sighting.
                    // A re-sent (or replayed) event for the same version stops here.
                    _ = _sessionRepo.UpdateSessionImeAgentVersionAsync(request.TenantId, request.SessionId, imeVersion)
                        .ContinueWith(async t =>
                        {
                            if (t.IsFaulted)
                            {
                                _logger.LogWarning(t.Exception?.InnerException,
                                    "ImeAgentVersion update failed (non-fatal)");
                                return;
                            }
                            if (!t.Result) return;
                            await RecordImeVersionSightingAsync(imeVersion, msiDownloadUrl, msiMatchedBy, request);
                        }, TaskScheduler.Default);
                }
            }

            if (TryComputeSessionApiLatency(request.Events, out var avgLatencyMs, out var apiRequestCount))
            {
                _ = _sessionRepo.UpdateSessionNetworkLatencyAsync(
                        request.TenantId, request.SessionId, avgLatencyMs, apiRequestCount)
                    .ContinueWith(t => _logger.LogWarning(t.Exception?.InnerException,
                        "Fire-and-forget UpdateSessionNetworkLatencyAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
            }

            if (TryExtractConnectionType(request.Events, out var connectionType))
            {
                _ = _sessionRepo.UpdateSessionConnectionTypeAsync(
                        request.TenantId, request.SessionId, connectionType)
                    .ContinueWith(t => _logger.LogWarning(t.Exception?.InnerException,
                        "Fire-and-forget UpdateSessionConnectionTypeAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
            }

            var classification = ClassifyEvents(storedEvents);

            foreach (var summary in classification.AppInstallUpdates.Values)
            {
                await _metricsRepo.StoreAppInstallSummaryAsync(summary.Summary);
            }

            if (classification.DeviceLocationEvent?.Data != null)
            {
                var geoData = classification.DeviceLocationEvent.Data;
                var geoTenantId = request.TenantId;
                var geoSessionId = request.SessionId;
                _ = _sessionRepo.UpdateSessionGeoAsync(
                    geoTenantId,
                    geoSessionId,
                    geoData.ContainsKey("country") ? geoData["country"]?.ToString() : null,
                    geoData.ContainsKey("region") ? geoData["region"]?.ToString() : null,
                    geoData.ContainsKey("city") ? geoData["city"]?.ToString() : null,
                    geoData.ContainsKey("loc") ? geoData["loc"]?.ToString() : null,
                    geoData.ContainsKey("asn") ? geoData["asn"]?.ToString() : null,
                    geoData.ContainsKey("asOrg") ? geoData["asOrg"]?.ToString() : null
                ).ContinueWith(t => _logger.LogWarning(t.Exception?.InnerException,
                    "Fire-and-forget UpdateSessionGeoAsync failed"), TaskContinuationOptions.OnlyOnFaulted);
            }

            var (statusTransitioned, whiteGloveStatusTransitioned, failureReason) =
                await UpdateSessionStatusAsync(request, sessionPrefix, classification, preFetchedStatus);

            // A terminal batch (one that drives Succeeded/Failed) takes its RebootCount from the
            // authoritative reconcile below, NOT the per-batch increment — otherwise the reboot
            // events would be added by the increment AND counted by the reconcile (double-count).
            // Non-terminal batches keep incrementing for a live in-flight value.
            var isTerminalBatch = classification.CompletionEvent != null
                || classification.FailureEvent != null
                || classification.EspFailureEvent != null
                || classification.GatherCompletionEvent != null;

            // The increment's post-merge snapshot (the ingest slice of the row, read projected —
            // SessionRowProjections.IngestSnapshot) serves the common case (non-terminal batch, no
            // transition, no diagnostics upload): it already reflects this batch's status transition
            // (written above) plus the counter merge. The whole row is read only below, where a
            // consumer needs it.
            SessionIngestSnapshot? snapshot = null;
            if (processedCount > 0)
            {
                snapshot = await _sessionRepo.IncrementSessionEventCountAsync(
                    request.TenantId,
                    request.SessionId,
                    processedCount,
                    classification.EarliestEventTimestamp,
                    classification.LatestEventTimestamp,
                    currentPhase: classification.LastPhaseChangeEvent?.Phase,
                    platformScriptIncrement: classification.PlatformScriptCount,
                    remediationScriptIncrement: classification.RemediationScriptCount,
                    rebootIncrement: isTerminalBatch ? 0 : classification.RebootCount,
                    upload: storedEvents);
            }

            // After the two session writes above: they move the start back when this batch carries an earlier event,
            // and the start is part of the index key. Not awaited, the agent does not wait for it.
            _ = _sessionRepo.UpsertEventTypeIndexBatchAsync(indexTenantId, indexSessionId, indexEvents)
                .ContinueWith(t => _logger.LogWarning(t.Exception?.InnerException,
                    "Event type index update failed (non-fatal)"), TaskContinuationOptions.OnlyOnFaulted);

            // IME pattern-drift loop: the agent's session-end histogram (every enabled pattern,
            // zeros included) folds into the global per-IME-version statistics, filtered to the
            // shipped catalog inside the service. Version from the event (the tracker saw IME's
            // own "Agent version is:" line) with the session row as fallback — the
            // ime_agent_version write above is fire-and-forget, so the row may lag in the same
            // batch. Fire-and-forget, never affects the ingest response.
            var patternHitsEvent = request.Events.FirstOrDefault(e =>
                e.EventType == AutopilotMonitor.Shared.Constants.EventTypes.ImePatternHits && e.Data != null);
            if (patternHitsEvent != null)
            {
                string? hitsImeVersion = null;
                if (patternHitsEvent.Data!.TryGetValue("imeVersion", out var imeVersionObj))
                    hitsImeVersion = imeVersionObj?.ToString();
                if (string.IsNullOrWhiteSpace(hitsImeVersion))
                    hitsImeVersion = snapshot?.ImeAgentVersion;

                _ = _imePatternHealth.RecordSessionHitsAsync(hitsImeVersion, patternHitsEvent.Data, request.TenantId, request.SessionId);
            }

            // Authoritative counter reconcile (EventCount + RebootCount): the LAST counter write
            // on terminal batches. Overwrites the live incremental values (self-correcting any
            // at-least-once double-count — event rows dedupe on deterministic RowKeys, the
            // read-modify-write increments above do not) and runs even on already-terminal batch
            // replays where UpdateSessionStatusAsync no-ops.
            // Idempotent (no-ops when already correct) and fail-soft.
            if (isTerminalBatch)
            {
                var skewScan = await _sessionRepo.ReconcileSessionCountersAsync(request.TenantId, request.SessionId);

                // CMTrace time-skew tripwire (goal state: never fires). Gated on the actual
                // status transition so terminal-batch REPLAYS (statusTransitioned == false)
                // cannot re-emit — the reconcile above runs on replays by design, the
                // tripwire must not. Fail-soft: ingest stays a 200 no matter what.
                if (skewScan != null && (statusTransitioned || whiteGloveStatusTransitioned))
                    await TryFireCmTraceSkewTripwireAsync(request.TenantId, request.SessionId,
                        snapshot?.AgentVersion, skewScan);
            }

            // Observation end: the batch carrying agent_shutting_down is the agent's last word.
            // On a terminal session an app row still InProgress now will never get a terminal
            // event — close it as Incomplete. The terminal seam already did this on the verdict
            // batch; this re-run catches rows opened after the verdict (the IME keeps installing
            // and the agent keeps watching after enrollment_complete). Non-terminal sessions
            // (reboot shutdown, WhiteGlove part 1) keep their rows open. Idempotent + fail-soft.
            // Same re-run for the registry failure codes (D-393): IME's registry code follows a
            // codeless failure by seconds and often lands after the verdict batch.
            if (classification.AgentShutdownEvent != null
                && snapshot != null
                && (snapshot.Status == SessionStatus.Succeeded
                    || snapshot.Status == SessionStatus.Failed
                    || snapshot.Status == SessionStatus.Incomplete))
            {
                await _metricsRepo.CloseOpenAppInstallsForSessionAsync(request.TenantId, request.SessionId);
                await _metricsRepo.ResolveRegistryFailureCodesForSessionAsync(request.TenantId, request.SessionId);
            }

            // Auto-analyze fan-out: enqueue a queue message instead of running fire-and-forget
            // Task.Run inside the function. The previous in-function approach could be killed
            // mid-flight by Functions scale-in (HTTP 200 returned → worker unloaded → rules
            // never persisted → user had to click "Analyze Now"). The queue worker runs the
            // RuleEngine in a separate invocation with retry + poison-queue semantics.
            // Manual "Analyze Now" remains as the user-side fallback if the enqueue itself
            // fails (producer is fail-soft and never throws on send errors).
            //
            // newRuleResults stays empty here — the rule engine now runs asynchronously and
            // results are not available before SendWebhookNotificationsAsync below. Webhooks
            // never received auto-analyze results in the previous fire-and-forget design either.
            var newRuleResults = new List<RuleResult>();
            if (classification.CompletionEvent != null || classification.FailureEvent != null)
            {
                await _analyzeProducer.EnqueueAsync(new AutopilotMonitor.Shared.Models.AnalyzeOnEnrollmentEndEnvelope
                {
                    TenantId = request.TenantId,
                    SessionId = request.SessionId,
                    Reason = classification.CompletionEvent != null
                        ? AutopilotMonitor.Functions.Services.Analyze.AnalyzeOnEnrollmentEndHandler.ReasonEnrollmentComplete
                        : AutopilotMonitor.Functions.Services.Analyze.AnalyzeOnEnrollmentEndHandler.ReasonEnrollmentFailed,
                    EnqueuedAt = DateTime.UtcNow,
                });
            }
            else
            {
                // Interim analyze triggers (evaluateOn on_event rules): when this non-terminal
                // batch contains an event type some active rule wants an interim run for,
                // enqueue one interim envelope carrying the matched types. The registry read is
                // cached (5-min TTL) and fail-soft, so the hot ingest path never pays a rules
                // read per batch and never throws here. Terminal batches skip this — their
                // enrollment-end envelope evaluates everything anyway.
                var interimTriggers = await _interimTriggerRegistry.GetAsync(request.TenantId);
                if (interimTriggers.OnEventTypes.Count > 0)
                {
                    var matchedTypes = storedEvents
                        .Select(e => e.EventType)
                        .Where(t => !string.IsNullOrEmpty(t) && interimTriggers.OnEventTypes.Contains(t))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (matchedTypes.Count > 0)
                    {
                        await _analyzeProducer.EnqueueAsync(new AutopilotMonitor.Shared.Models.AnalyzeOnEnrollmentEndEnvelope
                        {
                            TenantId = request.TenantId,
                            SessionId = request.SessionId,
                            Reason = AutopilotMonitor.Functions.Services.Analyze.AnalyzeOnEnrollmentEndHandler.ReasonInterimTrigger,
                            TriggerEventTypes = matchedTypes,
                            EnqueuedAt = DateTime.UtcNow,
                        });
                        _logger.LogInformation(
                            "{SessionPrefix} Interim analyze enqueued (triggers: {Triggers})",
                            sessionPrefix, string.Join(",", matchedTypes));
                    }
                }
            }

            var shutdownInventoryDetected = storedEvents.Any(e =>
                e.EventType == Shared.Constants.EventTypes.SoftwareInventoryAnalysis &&
                e.Data != null &&
                e.Data.ContainsKey("triggered_at") &&
                e.Data["triggered_at"]?.ToString() == "shutdown" &&
                e.Data.ContainsKey("chunk_index") &&
                Convert.ToInt32(e.Data["chunk_index"]) == 0);

            if (shutdownInventoryDetected)
            {
                // Find the first shutdown chunk to extract the optional WhiteGlove phase tag.
                // The handler reloads the full inventory from the Events table itself — this
                // is idempotent against queue re-deliveries and means we don't need to capture
                // the items here.
                var firstShutdownChunk = storedEvents
                    .Where(e => e.EventType == Shared.Constants.EventTypes.SoftwareInventoryAnalysis &&
                        e.Data != null &&
                        e.Data.ContainsKey("triggered_at") &&
                        e.Data["triggered_at"]?.ToString() == "shutdown")
                    .OrderBy(e => Convert.ToInt32(e.Data!.GetValueOrDefault("chunk_index", 0)))
                    .FirstOrDefault();

                int? whiteGlovePart = null;
                if (firstShutdownChunk?.Data != null &&
                    firstShutdownChunk.Data.TryGetValue("whiteglove_part", out var wgPartObj))
                {
                    whiteGlovePart = Convert.ToInt32(wgPartObj);
                }

                // Hand off to the vulnerability-correlate queue. Replaces the previous
                // fire-and-forget Task.Run that could be killed mid-flight by Azure Functions
                // scale-in (HTTP 200 returned → worker unloaded → vulnerability report never
                // persisted). Producer is fail-soft — a missed enqueue degrades to "no report"
                // and the user can manually rescan via the UI.
                await _vulnProducer.EnqueueAsync(new VulnerabilityCorrelateEnvelope
                {
                    TenantId       = request.TenantId,
                    SessionId      = request.SessionId,
                    WhiteGlovePart = whiteGlovePart,
                    Reason         = whiteGlovePart == 1
                        ? VulnerabilityCorrelateHandler.ReasonWhiteGlovePart1Inventory
                        : VulnerabilityCorrelateHandler.ReasonShutdownInventory,
                    EnqueuedAt     = DateTime.UtcNow,
                });
            }

            // Cumulative event counter on the TENANT row: the platform-wide figure is rolled up
            // from the tenant rows, so no batch ever touches the one global PlatformStats row.
            if (processedCount > 0)
                _ = _metricsRepo.IncrementTenantStatAsync(request.TenantId, nameof(TenantStats.TotalEventsProcessed), processedCount)
                    .ContinueWith(t => _logger.LogWarning(t.Exception?.InnerException,
                        "Fire-and-forget IncrementTenantStatAsync failed"), TaskContinuationOptions.OnlyOnFaulted);

            _ = RecordGatherRuleStatsAsync(request.TenantId, storedEvents)
                .ContinueWith(t => _logger.LogWarning(t.Exception?.InnerException,
                    "Fire-and-forget RecordGatherRuleStatsAsync failed"), TaskContinuationOptions.OnlyOnFaulted);

            if (classification.DiagnosticsUploadedEvent != null)
            {
                var data = classification.DiagnosticsUploadedEvent.Data;
                var blobName = data?.ContainsKey("blobName") == true
                    ? data["blobName"]?.ToString()
                    : null;
                // Older agents don't send `destination` — pass null, repo leaves the
                // column unchanged (legacy-row default at read-time is CustomerSas).
                var destination = data?.ContainsKey("destination") == true
                    ? data["destination"]?.ToString()
                    : null;
                // server_action_executed (on-demand collection) carries no destination at all —
                // infer Hosted from the tenant-prefixed blob-name shape. Without this the
                // download route would look in the customer's container for a hosted blob.
                destination = InferDiagnosticsDestination(destination, blobName, request.TenantId);
                if (!string.IsNullOrEmpty(blobName))
                {
                    await _sessionRepo.UpdateSessionDiagnosticsBlobAsync(
                        request.TenantId, request.SessionId, blobName,
                        string.IsNullOrEmpty(destination) ? null : destination);
                }
            }

            // The whole row is read only where a consumer needs it: terminal batches
            // (ReconcileSessionCountersAsync wrote after the increment), diagnostics uploads (blob
            // fields), status or WhiteGlove transitions (webhooks, SLA) — and when no increment ran
            // or it returned null (missing row, exhausted ETag retries). Every other batch works off
            // the projected snapshot; here it is derived from the full read so both paths agree.
            SessionSummary? updatedSession = null;
            if (isTerminalBatch || classification.DiagnosticsUploadedEvent != null
                || statusTransitioned || whiteGloveStatusTransitioned || snapshot == null)
            {
                updatedSession = await _sessionRepo.GetSessionAsync(request.TenantId, request.SessionId);
                snapshot = updatedSession != null ? SessionIngestSnapshot.From(updatedSession) : null;
            }

            // NOTE: long-running InProgress sessions are handled authoritatively by
            // MaintenanceService.MarkStalledSessionsAsTimedOutAsync (Stalled at 2h agent-silence,
            // Failed at SessionTimeoutHours, with a SessionTimeouts OpsEvent). A per-batch warning
            // here was pure observability noise (fired on every ingest of a >4h session, strictly
            // later than maintenance's first action) and was removed.

            if (classification.WhiteGloveEvent != null && snapshot?.IsPreProvisioned != true)
            {
                _logger.LogError(
                    "{SessionPrefix} WhiteGlove status update not persisted after retries and fallback. " +
                    "IsPreProvisioned={IsPreProvisioned}, Status={Status}. " +
                    "Proceeding with 200 to allow agent spool drain.",
                    sessionPrefix, snapshot?.IsPreProvisioned, snapshot?.Status);
            }

            await SendWebhookNotificationsAsync(
                request, classification, updatedSession,
                statusTransitioned, whiteGloveStatusTransitioned, failureReason, newRuleResults);

            if (statusTransitioned && updatedSession?.Status == SessionStatus.Failed)
            {
                _ = _slaBreachService.EvaluateSessionCompletionAsync(request.TenantId, updatedSession);
            }

            // AdminAction is the authoritative portal-button signal to the agent. Read
            // SessionSummary.AdminMarkedAction, which is set EXCLUSIVELY by
            // MarkSessionSucceededFunction / MarkSessionFailedFunction. Previously this was
            // inferred from "status final + current event not a completion marker", which
            // fired falsely for every post-completion agent event (agent_shutting_down,
            // diagnostics_uploaded, enrollment_summary_shown) — making the agent believe an
            // admin had clicked Mark-Succeeded after its own completion.
            string? adminAction = snapshot?.AdminMarkedAction;
            if (!string.IsNullOrEmpty(adminAction))
            {
                _logger.LogInformation(
                    "{SessionPrefix} Admin override detected (AdminMarkedAction) — signaling agent: AdminAction={AdminAction}",
                    sessionPrefix, adminAction);
            }

            List<ServerAction>? pendingActions = null;
            if (snapshot != null && !string.IsNullOrEmpty(snapshot.PendingActionsJson))
            {
                var fetched = await _sessionRepo.FetchAndClearPendingActionsAsync(request.TenantId, request.SessionId);
                if (fetched.Count > 0)
                {
                    pendingActions = fetched;
                    foreach (var a in fetched)
                    {
                        _telemetryClient.TrackEvent("ServerActionDelivered", new Dictionary<string, string>
                        {
                            { "tenantId", request.TenantId },
                            { "sessionId", request.SessionId },
                            { "actionType", a.Type ?? string.Empty },
                            { "reason", a.Reason ?? string.Empty },
                            { "ruleId", a.RuleId ?? string.Empty },
                            { "queuedAt", a.QueuedAt.ToString("O") },
                            { "ageSeconds", ((int)(DateTime.UtcNow - a.QueuedAt).TotalSeconds).ToString() }
                        });
                    }
                    _logger.LogInformation(
                        "{SessionPrefix} Delivering {Count} server action(s): [{Types}]",
                        sessionPrefix, fetched.Count, string.Join(",", fetched.Select(a => a.Type)));
                }
            }

            var signalRMessages = BuildSignalRMessages(request, snapshot, processedCount, newRuleResults);

            return new EventIngestResult
            {
                EventsProcessed = processedCount,
                AdminAction     = adminAction,
                PendingActions  = pendingActions,
                SignalRMessages = signalRMessages,
            };
        }

        /// <summary>
        /// One sighting of <paramref name="imeVersion"/> by this session against the global
        /// version history. The repository rejects implausible strings before writing
        /// (<see cref="ImeVersionSighting.Rejected"/> → nothing else happens); a first
        /// fleet-wide sighting raises the ops event and queues the installer archive; a known,
        /// not-yet-archived version may be re-queued when this session brings an authoritative
        /// CSP URL. Fail-soft: runs on the fire-and-forget continuation of the session stamp.
        /// </summary>
        private async Task RecordImeVersionSightingAsync(
            string imeVersion, string? msiDownloadUrl, string? msiMatchedBy, IngestEventsRequest request)
        {
            ImeVersionSighting? sighting;
            try
            {
                sighting = await _sessionRepo.RecordImeVersionAsync(imeVersion, request.TenantId, request.SessionId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ImeVersionHistory update failed (non-fatal)");
                return;
            }

            if (sighting?.IsNew == true)
            {
                await _opsEventService.RecordNewImeVersionDetectedAsync(
                    imeVersion, request.TenantId, request.SessionId);

                // First fleet-wide sighting → archive the installer binary. The
                // archiver verifies the package's ProductVersion against every
                // candidate host, so a first sighting without a CSP URL is fine.
                // Producer is fail-soft; worker pauses on ImeMsiArchivingEnabled=false.
                await EnqueueImeMsiArchiveAsync(imeVersion, msiDownloadUrl, msiMatchedBy, request);
            }
            else if (ImeMsiArchiver.ShouldRequeueOnSighting(sighting, msiDownloadUrl, msiMatchedBy, DateTime.UtcNow))
            {
                // Known but not archived (no host served the build at first sighting,
                // or the version predates the archiver) and THIS session brings a
                // version-authoritative CSP URL → one more try, at most once per
                // backoff window. The Queued stamp is what other sessions of the
                // same version see, so they don't pile on.
                await _sessionRepo.UpdateImeVersionArchiveInfoAsync(
                    imeVersion, ImeMsiArchiver.Statuses.Queued, null, null, null, null);
                await EnqueueImeMsiArchiveAsync(imeVersion, msiDownloadUrl, msiMatchedBy, request);
            }
        }

        /// <summary>
        /// Session-wide API latency projection: the agent emits cumulative counters
        /// (net_total_latency_ms / net_total_requests) in every agent_metrics_snapshot, so
        /// the LAST snapshot of the batch carries the whole-session average up to now and a
        /// plain overwrite is idempotent against replays. Agents predating the field simply
        /// never match (net_total_latency_ms absent) — no fallback, fleet turns over
        /// per-enrollment. Exposed as internal for unit testing.
        /// </summary>
        /// <summary>
        /// Fire-and-forget enqueue of the installer-archive job for an IME version; the
        /// producer is fail-soft (a lost message means "not auto-archived", the operator-side
        /// blob backfill is the manual fallback).
        /// </summary>
        private Task EnqueueImeMsiArchiveAsync(
            string imeVersion, string? msiDownloadUrl, string? msiMatchedBy, IngestEventsRequest request)
            => _imeMsiArchiveProducer.EnqueueAsync(new ImeMsiArchiveEnvelope
            {
                Version = imeVersion,
                MsiDownloadUrl = msiDownloadUrl,
                MsiMatchedBy = msiMatchedBy,
                TenantId = request.TenantId,
                SessionId = request.SessionId,
                EnqueuedAt = DateTime.UtcNow,
            });

        internal static bool TryComputeSessionApiLatency(
            List<EnrollmentEvent> events, out double avgLatencyMs, out int requestCount)
        {
            avgLatencyMs = 0;
            requestCount = 0;
            var snapshot = events.LastOrDefault(e =>
                e.EventType == Shared.Constants.EventTypes.AgentMetricsSnapshot &&
                e.Data?.ContainsKey("net_total_latency_ms") == true);
            if (snapshot?.Data == null ||
                !TryGetDouble(snapshot.Data, "net_total_latency_ms", out var totalLatencyMs) ||
                !TryGetDouble(snapshot.Data, "net_total_requests", out var totalRequests) ||
                totalRequests <= 0)
            {
                return false;
            }

            avgLatencyMs = Math.Round(totalLatencyMs / totalRequests, 1);
            requestCount = (int)totalRequests;
            return true;
        }

        /// <summary>
        /// Connection-type projection: the agent stamps connectionType ("WiFi"/"Ethernet")
        /// into every network_interface_info emission (initial collect + re-collect), so the
        /// LAST event of the batch carries the current media and a plain overwrite is
        /// idempotent against replays. The no-NIC payload ({"status":"no_active_interface"})
        /// carries no connectionType and never matches. Values outside WiFi/Ethernet are
        /// dropped defensively. Exposed as internal for unit testing.
        /// </summary>
        internal static bool TryExtractConnectionType(
            List<EnrollmentEvent> events, out string connectionType)
        {
            connectionType = string.Empty;
            var nicEvent = events.LastOrDefault(e =>
                e.EventType == Shared.Constants.EventTypes.NetworkInterfaceInfo &&
                e.Data?.ContainsKey("connectionType") == true);
            var raw = nicEvent?.Data?["connectionType"]?.ToString();
            if (raw != "WiFi" && raw != "Ethernet")
                return false;
            connectionType = raw;
            return true;
        }

        /// <summary>
        /// Numeric reader for agent event Data values, which arrive as boxed Newtonsoft
        /// primitives (integer → long, decimal → double) — same coercion ladder as
        /// PlatformMetricsService.GetDouble (the proven parser for these snapshot fields),
        /// plus invariant-culture string parsing. Exposed as internal for unit testing.
        /// </summary>
        internal static bool TryGetDouble(Dictionary<string, object> data, string key, out double value)
        {
            value = 0;
            if (!data.TryGetValue(key, out var raw))
                return false;
            switch (raw)
            {
                case double d: value = d; return true;
                case int i: value = i; return true;
                case long l: value = l; return true;
                case float f: value = f; return true;
            }
            return double.TryParse(raw?.ToString(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// CMTrace time-skew regression tripwire. Evaluates the per-source timestamp-delta
        /// samples the counter reconcile collected and emits a CmTraceTimeSkewRegression ops
        /// event when the IME-derived events diverge from the other sources by a clean
        /// 15-minute-grid multiple (see <see cref="CmTraceSkewTripwire"/>). One extra bounded
        /// storage read happens ONLY on the suspicion path (≈ never): the sourceOffsetOrigin
        /// histogram that rules out writer-declared ("bias") offsets, which come verbatim
        /// from the log line and cannot be an anchoring regression.
        /// </summary>
        private async Task TryFireCmTraceSkewTripwireAsync(
            string tenantId, string sessionId, string? agentVersion, SessionSkewScan skewScan)
        {
            try
            {
                if (string.Equals(_configuration[CmTraceSkewTripwireKillSwitchSetting], "true", StringComparison.OrdinalIgnoreCase))
                    return;

                var result = CmTraceSkewTripwire.Evaluate(skewScan);
                if (result == null)
                    return;

                var histogram = await _sessionRepo.GetImeOffsetOriginHistogramAsync(tenantId, sessionId);
                if (CmTraceSkewTripwire.IsBiasDominated(histogram))
                {
                    _logger.LogInformation(
                        "CMTrace skew tripwire suppressed for session {SessionId}: grid divergence {DiffMinutes:+0.0;-0.0} min, but IME offsets are bias-dominated (writer-declared)",
                        sessionId, result.DiffMinutes);
                    return;
                }

                var origins = string.Join(", ",
                    histogram.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"));
                var message =
                    $"IME-derived events skewed {result.DiffMinutes:+0.0;-0.0} min vs other sources " +
                    $"({result.GridSteps}x15min grid, residual {result.ResidualMinutes:0.0} min, {result.GridConformantFraction:P0} of IME samples on grid; " +
                    $"median dIME {result.MedianImeDeltaMinutes:0.0} / dOther {result.MedianOtherDeltaMinutes:0.0} min; " +
                    $"{result.ImeSampleCount}/{result.OtherSampleCount} samples over {result.ImeBatchCount}/{result.OtherBatchCount} batches; " +
                    $"ingest era from {result.EraStartUtc:yyyy-MM-ddTHH:mm:ss}Z, {result.ImeSamplesOutsideEra}/{result.OtherSamplesOutsideEra} older samples excluded; " +
                    $"origins: {(origins.Length > 0 ? origins : "none")})";

                await _opsEventService.RecordCmTraceTimeSkewRegressionAsync(tenantId, sessionId, agentVersion, message, new
                {
                    sessionId,
                    agentVersion,
                    diffMinutes = Math.Round(result.DiffMinutes, 2),
                    gridSteps = result.GridSteps,
                    residualMinutes = Math.Round(result.ResidualMinutes, 2),
                    gridConformantFraction = Math.Round(result.GridConformantFraction, 3),
                    medianImeDeltaMinutes = Math.Round(result.MedianImeDeltaMinutes, 2),
                    medianOtherDeltaMinutes = Math.Round(result.MedianOtherDeltaMinutes, 2),
                    imeSampleCount = result.ImeSampleCount,
                    otherSampleCount = result.OtherSampleCount,
                    imeBatchCount = result.ImeBatchCount,
                    otherBatchCount = result.OtherBatchCount,
                    eraStartUtc = result.EraStartUtc,
                    imeSamplesOutsideEra = result.ImeSamplesOutsideEra,
                    otherSamplesOutsideEra = result.OtherSamplesOutsideEra,
                    sourceOffsetOrigins = histogram,
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CMTrace skew tripwire failed for session {SessionId}", sessionId);
            }
        }

        /// <summary>
        /// Stamps authoritative server-side fields onto all events before storage.
        /// TenantId and SessionId always come from the validated request metadata,
        /// overriding any values the agent may have sent per-event. SentAt is the
        /// request-level device-clock send time (P14) — one value for every event of
        /// the batch, null for agents that pre-date the X-Send-Time-Utc header.
        /// Exposed as internal for unit testing.
        /// </summary>
        internal static void StampServerFields(
            List<EnrollmentEvent> events, string tenantId, string sessionId, DateTime receivedAt,
            DateTime? sentAt = null)
        {
            foreach (var evt in events)
            {
                evt.ReceivedAt = receivedAt;
                evt.SentAt = sentAt;
                evt.TenantId = tenantId;
                evt.SessionId = sessionId;
            }
        }

        /// <summary>
        /// Sanitizes agent-side timestamps on all events by clamping out-of-range values.
        /// When a timestamp is clamped, the original value is preserved in OriginalTimestamp
        /// and TimestampClamped is set to true — keeping the raw data available for
        /// troubleshooting and root-cause analysis of clock issues on devices.
        ///
        /// Emits structured logs for observability:
        /// - Debug level per clamped event (TenantId/SessionId/EventType/drift) — opt-in via log level
        /// - One Warning per ingest batch that had any clamping, with aggregate counts and max drifts.
        ///   This is what to query in App Insights to find bad-clock devices:
        ///     traces | where message startswith "Agent clock skew"
        ///
        /// Exposed as internal for unit testing.
        /// </summary>
        internal static void SanitizeEventTimestamps(List<EnrollmentEvent> events, DateTime utcNow, ILogger? logger = null)
        {
            int clampedPast = 0;
            int clampedFuture = 0;
            double maxPastDriftHours = 0;
            double maxFutureDriftHours = 0;

            foreach (var evt in events)
            {
                var original = evt.Timestamp;
                var sanitized = EventTimestampValidator.SanitizeTimestamp(original, utcNow);
                if (sanitized == original)
                    continue;

                evt.OriginalTimestamp = original;
                evt.TimestampClamped = true;
                evt.Timestamp = sanitized;

                // Classify the clamping direction (for aggregate stats) and track max drift.
                // Compare in UTC so Local/Unspecified Kinds don't skew the direction check.
                // Note: catastrophic values like DateTime.MinValue fall into the "past" bucket
                // with a very large drift — this is intentional and makes them easy to spot in logs.
                var originalUtc = EventTimestampValidator.EnsureUtc(original);
                if (originalUtc > utcNow)
                {
                    clampedFuture++;
                    var drift = (originalUtc - utcNow).TotalHours;
                    if (drift > maxFutureDriftHours) maxFutureDriftHours = drift;
                }
                else
                {
                    clampedPast++;
                    var drift = (utcNow - originalUtc).TotalHours;
                    if (drift > maxPastDriftHours) maxPastDriftHours = drift;
                }

                logger?.LogDebug(
                    "Event timestamp clamped: TenantId={TenantId}, SessionId={SessionId}, EventType={EventType}, Original={Original:O}, Sanitized={Sanitized:O}",
                    evt.TenantId, evt.SessionId, evt.EventType, original, sanitized);
            }

            if (clampedPast + clampedFuture > 0 && logger != null)
            {
                // Pull tenant/session from the first clamped event (all events in a batch share the same context).
                var firstClamped = events.Find(e => e.TimestampClamped);
                logger.LogWarning(
                    "Agent clock skew detected: TenantId={TenantId}, SessionId={SessionId}, TotalEvents={TotalEvents}, ClampedPast={ClampedPast}, ClampedFuture={ClampedFuture}, MaxPastDriftHours={MaxPastDriftHours:F1}, MaxFutureDriftHours={MaxFutureDriftHours:F1}",
                    firstClamped?.TenantId,
                    firstClamped?.SessionId,
                    events.Count,
                    clampedPast,
                    clampedFuture,
                    maxPastDriftHours,
                    maxFutureDriftHours);
            }
        }

    }

    /// <summary>
    /// Result shape returned by <see cref="EventIngestProcessor.ProcessEventsAsync"/>. Mirrors
    /// the control-signal fields the V2 agent's UploadResult parser reads from the 2xx body
    /// (Plan §M4.6.ε) plus the SignalR messages for the real-time UI push.
    /// </summary>
    public sealed class EventIngestResult
    {
        public int EventsProcessed { get; set; }
        public string? AdminAction { get; set; }
        public List<ServerAction>? PendingActions { get; set; }
        public SignalRMessageAction[] SignalRMessages { get; set; } = Array.Empty<SignalRMessageAction>();
    }
}

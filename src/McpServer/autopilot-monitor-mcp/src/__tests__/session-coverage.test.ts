/**
 * Observation-coverage block of get_session(view="summary"): a pure fold over the health/lifecycle
 * events the agent already emits. Every branch here mirrors one agent emit site — the payload
 * keys are the ones the agent writes (see session-coverage.ts), typed loosely because half of
 * them arrive as strings (Dictionary<string,string> posts) and half as numbers.
 */
import { describe, it, expect } from 'vitest';
import { buildSessionCoverage, COVERAGE_EVENT_FIELDS, COVERAGE_EVENT_TYPES } from '../session-coverage.js';
import { SUMMARY_EVENT_FIELDS } from '../tools/shared.js';

const T0 = Date.UTC(2026, 8, 3, 15, 0, 0);
const at = (offsetSec: number): string => new Date(T0 + offsetSec * 1000).toISOString();

const ev = (eventType: string, offsetSec: number, data: Record<string, unknown> = {}, extra: Record<string, unknown> = {}) => ({
  eventType,
  timestamp: at(offsetSec),
  severity: 'Info',
  data,
  ...extra,
});

const SESSION = { startedAt: at(0) };

describe('buildSessionCoverage — clean session', () => {
  it('reports full coverage with no gaps', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 5, { previousExitType: '' }),
      ev('esp_phase_changed', 60),
      ev('diagnostics_uploaded', 900, { blobName: 'x.zip', destination: 'Hosted' }),
    ]);
    expect(c.gaps).toEqual([]);
    expect(c.window.observedFrom).toBe(at(5));
    expect(c.window.startedAtBackdatedSeconds).toBe(5);
    expect(c.window.agentStarts).toBe(1);
    expect(c.window.previousExitTypes).toEqual([]);
    expect(c.window.lateStart).toBeNull();
    expect(c.window.historicReplaySuppressed).toBeNull();
    expect(c.imeTracker).toEqual({ degraded: false });
    expect(c.collectors).toEqual([]);
    expect(c.upload).toEqual({ spoolPressure: false, poisonedItems: 0, blocked: false, backpressureEpisodes: 0, diskSpaceLow: false });
    // Older agents report no packaging counters — status only, no truncated flag.
    expect(c.diagnostics).toEqual({ status: 'uploaded' });
  });

  it('ignores events outside the coverage set and tolerates missing data', () => {
    const c = buildSessionCoverage({ startedAt: null }, [
      { eventType: 'app_install_failed', timestamp: at(1) },
      { eventType: 'agent_started', timestamp: at(2) },
    ]);
    expect(c.window.sessionStartedAt).toBeNull();
    expect(c.window.startedAtBackdatedSeconds).toBeNull();
    expect(c.gaps).toEqual([]);
  });
});

describe('buildSessionCoverage — observation window', () => {
  it('reports starts that failed to register before the agent finally registered', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 5, {
        priorRegistrationFailedRuns: '2',
        priorRegistrationInterceptedRuns: 2,
        priorRegistrationLastOutcome: 'AuthFailed',
        priorRegistrationNetworkChanged: 'True',
      }),
    ]);
    expect(c.window.registrationRetries).toEqual([
      { at: at(5), failedRuns: 2, interceptedRuns: 2, lastOutcome: 'AuthFailed', networkChanged: true },
    ]);
    expect(c.gaps).toEqual([
      expect.stringContaining(`Before the agent start at ${at(5)}, 2 start(s) of this session failed to register, 2 of them answered by something on the network path instead of the backend; the network differed from the failed start`),
    ]);
  });

  it('keeps an unknown network flag unknown and ignores starts without failed registrations', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 5, { priorRegistrationFailedRuns: 0 }),
      ev('agent_started', 50, { previousExitType: 'reboot_kill', priorRegistrationFailedRuns: 1, priorRegistrationLastOutcome: 'Failed' }),
    ]);
    expect(c.window.registrationRetries).toEqual([
      { at: at(50), failedRuns: 1, interceptedRuns: null, lastOutcome: 'Failed', networkChanged: null },
    ]);
    const retryGap = c.gaps.find((g) => g.includes('failed to register')) ?? '';
    expect(retryGap).not.toContain('network');
  });

  it('omits registrationRetries when no start reports failed registrations', () => {
    const c = buildSessionCoverage(SESSION, [ev('agent_started', 5)]);
    expect(c.window).not.toHaveProperty('registrationRetries');
  });

  it('flags a missing agent_started', () => {
    const c = buildSessionCoverage(SESSION, [ev('esp_phase_changed', 10)]);
    expect(c.window.observedFrom).toBeNull();
    expect(c.diagnostics.status).toBe('not_collected');
    expect(c.gaps).toHaveLength(1);
    expect(c.gaps[0]).toContain('No agent_started');
  });

  it('flags a back-dated session start (IME replay reconstruction) beyond a minute', () => {
    const c = buildSessionCoverage({ startedAt: at(-3600) }, [ev('agent_started', 0)]);
    expect(c.window.startedAtBackdatedSeconds).toBe(3600);
    expect(c.gaps.some((g) => g.includes('3600 s before the first agent_started'))).toBe(true);
  });

  it('never reports a negative back-date when startedAt is after the first start', () => {
    const c = buildSessionCoverage({ startedAt: at(100) }, [ev('agent_started', 0)]);
    expect(c.window.startedAtBackdatedSeconds).toBe(0);
    expect(c.gaps).toEqual([]);
  });

  it('counts restarts and their previous exit types, earliest start first regardless of input order', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 700, { previousExitType: 'Crash' }),
      ev('agent_started', 0),
      ev('agent_started', 300, { previousExitType: 'Reboot' }),
      ev('agent_started', 900, { previousExitType: 'Crash' }),
    ]);
    expect(c.window.observedFrom).toBe(at(0));
    expect(c.window.agentStarts).toBe(4);
    expect(c.window.previousExitTypes).toEqual(['Reboot', 'Crash']);
    expect(c.gaps).toEqual([expect.stringContaining('started 4 times (previous exit: Reboot, Crash)')]);
  });

  it('surfaces agent_late_start even at Info severity (successful session) with the agent note', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('agent_late_start', 200, { bootToAgentStartSeconds: '1800', agentUptimeSeconds: 120, outcome: 'Succeeded', note: 'Agent arrived after the work was done.' }),
    ]);
    expect(c.window.lateStart).toEqual({ bootToAgentStartSeconds: 1800, agentUptimeSeconds: 120, outcome: 'Succeeded', note: 'Agent arrived after the work was done.' });
    expect(c.gaps).toEqual([expect.stringMatching(/^Low observation coverage \(agent started 1800 s after boot, ran 120 s\): Agent arrived after the work was done\.$/)]);
  });

  it('surfaces suppressed historic IME replay with the earliest rejected timestamp', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('historic_ime_replay_detected', 1, { decision: 'historic_ime_replay_suppressed', earliestRejectedSourceTimestamp: '2026-08-01T00:00:00.0000000Z' }),
    ]);
    expect(c.window.historicReplaySuppressed).toEqual({ earliestRejectedSourceTimestamp: '2026-08-01T00:00:00.0000000Z' });
    expect(c.gaps).toEqual([expect.stringContaining('earliest 2026-08-01T00:00:00.0000000Z')]);
  });
});

describe('buildSessionCoverage — IME log tracker', () => {
  it('projects ime_tracker_degraded with a calibrated budget-break line', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('ime_tracker_degraded', 50, { file: 'AgentExecutor.log', oversizedLines: 0, regexTimeouts: 0, lineBudgetBreaks: 1, unanchoredPatterns: 0, firstSkippedPattern: 'PS-SCRIPT-GENERATED' }, { severity: 'Warning' }),
    ]);
    expect(c.imeTracker).toEqual({
      degraded: true,
      file: 'AgentExecutor.log',
      firstSkippedPattern: 'PS-SCRIPT-GENERATED',
      lineBudgetBreaks: 1,
      regexTimeouts: 0,
      oversizedLines: 0,
      unanchoredPatterns: 0,
    });
    expect(c.gaps).toEqual([
      'IME log tracker skipped the remaining patterns on 1 line(s) (first skipped: PS-SCRIPT-GENERATED) in AgentExecutor.log: the absence of an IME-derived event is not fully provable for this session.',
    ]);
  });

  it('prefers whole-session totals from ime_pattern_hits over the first-pass counters', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('ime_tracker_degraded', 50, { file: 'AppWorkload.log', lineBudgetBreaks: 1, regexTimeouts: 0, oversizedLines: 0 }),
      ev('ime_pattern_hits', 900, { linesRead: 12000, lineBudgetBreaks: 7, regexTimeouts: 2, oversizedLines: 1 }, { severity: 'Debug' }),
    ]);
    expect(c.imeTracker.sessionTotals).toEqual({ linesRead: 12000, lineBudgetBreaks: 7, regexTimeouts: 2, oversizedLines: 1, overwriteRewinds: null, overwriteBytesReprocessed: null, passMaxMs: null, passGapMaxMs: null });
    expect(c.gaps[0]).toContain('skipped the remaining patterns on 7 line(s)');
    expect(c.gaps[0]).toContain('gave up on 2 line(s) after a regex timeout');
    expect(c.gaps[0]).toContain('dropped 1 oversized line(s)');
  });

  it('keeps session totals on a healthy tracker without declaring a gap', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('ime_pattern_hits', 900, { linesRead: 800, lineBudgetBreaks: 0, regexTimeouts: 0, oversizedLines: 0 }),
    ]);
    expect(c.imeTracker).toEqual({ degraded: false, sessionTotals: { linesRead: 800, lineBudgetBreaks: 0, regexTimeouts: 0, oversizedLines: 0, overwriteRewinds: null, overwriteBytesReprocessed: null, passMaxMs: null, passGapMaxMs: null } });
    expect(c.gaps).toEqual([]);
  });

  it('reports re-read overwritten log blocks as recovered data — a note, never a gap or degradation', () => {
    // Agents ≥ 2.0.1458: IME processes overwrite each other's bytes in AgentExecutor.log and
    // IntuneManagementExtension.log; the tracker re-reads the changed blocks and counts them.
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('ime_pattern_hits', 900, { linesRead: 8957, lineBudgetBreaks: 0, regexTimeouts: 0, oversizedLines: 0, overwriteRewinds: 6, overwriteBytesReprocessed: 5120 }, { severity: 'Debug' }),
    ]);
    expect(c.imeTracker.degraded).toBe(false);
    expect(c.imeTracker.sessionTotals).toEqual({ linesRead: 8957, lineBudgetBreaks: 0, regexTimeouts: 0, oversizedLines: 0, overwriteRewinds: 6, overwriteBytesReprocessed: 5120, passMaxMs: null, passGapMaxMs: null });
    expect(c.imeTracker.note).toBe('6 log block(s) a concurrent IME process had overwritten were re-read (5 KB) — script results and exit codes in them are complete, not missing.');
    expect(c.gaps).toEqual([]);
  });

  it('adds no note when nothing was overwritten or the agent predates the counter', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('ime_pattern_hits', 900, { linesRead: 800, lineBudgetBreaks: 0, regexTimeouts: 0, oversizedLines: 0, overwriteRewinds: 0, overwriteBytesReprocessed: 0 }),
    ]);
    expect(c.imeTracker.note).toBeUndefined();
  });

  it('reports a poll-loop pause of 5 s or more as late reading — a note, never a gap', () => {
    // Session c3ecb568: the tracker loop was not scheduled for 26 s at 100 % VM CPU; the lines
    // written meanwhile were read afterwards with their own timestamps intact.
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('ime_pattern_hits', 900, { linesRead: 8422, lineBudgetBreaks: 0, regexTimeouts: 0, oversizedLines: 0, overwriteRewinds: 11, overwriteBytesReprocessed: 1725, passMaxMs: 180, passGapMaxMs: 26100 }, { severity: 'Debug' }),
    ]);
    expect(c.imeTracker.degraded).toBe(false);
    expect(c.imeTracker.sessionTotals?.passGapMaxMs).toBe(26100);
    expect(c.imeTracker.note).toBe(
      '11 log block(s) a concurrent IME process had overwritten were re-read (2 KB) — script results and exit codes in them are complete, not missing. '
      + 'The IME log tracker paused for up to 26 s (longest pass 0.2 s, longest gap between passes 26.1 s)'
      + " — lines written meanwhile were read late, not lost: every event keeps its log line's own timestamp.",
    );
    expect(c.gaps).toEqual([]);
  });

  it('stays silent about poll timing below the 5 s threshold', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('ime_pattern_hits', 900, { linesRead: 800, lineBudgetBreaks: 0, regexTimeouts: 0, oversizedLines: 0, overwriteRewinds: 0, overwriteBytesReprocessed: 0, passMaxMs: 4999, passGapMaxMs: 800 }),
    ]);
    expect(c.imeTracker.sessionTotals?.passMaxMs).toBe(4999);
    expect(c.imeTracker.note).toBeUndefined();
  });
});

describe('buildSessionCoverage — collectors, upload, disk', () => {
  it('deduplicates collector_degraded by (collector, reason) and keeps the first occurrence', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('collector_degraded', 20, { collector: 'HelloTracker', reason: 'watcher_arm_failed', errorType: 'UnauthorizedAccessException' }, { source: 'HelloTracker' }),
      ev('collector_degraded', 25, { collector: 'HelloTracker', reason: 'watcher_arm_failed' }),
      ev('collector_degraded', 30, { collector: 'WindowsUpdateTracker', reason: 'subscription_failed' }),
    ]);
    expect(c.collectors).toEqual([
      { collector: 'HelloTracker', reason: 'watcher_arm_failed', errorType: 'UnauthorizedAccessException', at: at(20) },
      { collector: 'WindowsUpdateTracker', reason: 'subscription_failed', errorType: null, at: at(30) },
    ]);
    expect(c.gaps).toEqual([
      expect.stringContaining('Collector HelloTracker degraded (watcher_arm_failed, UnauthorizedAccessException)'),
      expect.stringContaining('Collector WindowsUpdateTracker degraded (subscription_failed)'),
    ]);
  });

  it('folds spool pressure, poison (summed itemCount), block, backpressure and low disk', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('spool_pressure_detected', 100, { pendingItemCount: 2400, pendingBytes: 6000000 }),
      ev('telemetry_upload_poisoned', 110, { kind: 'Oversize', itemCount: 1 }),
      ev('telemetry_upload_poisoned', 120, { kind: 'BackendDeclared', itemCount: '3' }),
      ev('telemetry_upload_blocked', 130, { reason: 'permanent 4xx' }),
      ev('ingress_backpressure', 140, { origin: 'ime' }),
      ev('ingress_backpressure', 141, { origin: 'ime' }),
      ev('disk_space_low', 150, { disk_free_gb: 1.4, disk_total_gb: 256, threshold_gb: 2 }),
    ]);
    expect(c.upload).toEqual({ spoolPressure: true, poisonedItems: 4, blocked: true, backpressureEpisodes: 2, diskSpaceLow: true });
    expect(c.gaps).toEqual([
      expect.stringContaining('Telemetry spool pressure (2400 items pending)'),
      expect.stringContaining('4 telemetry item(s) were quarantined as poison and never uploaded (Oversize, BackendDeclared)'),
      expect.stringContaining('Telemetry upload was blocked'),
      expect.stringContaining('System drive ran low on space (1.4 GB free)'),
    ]);
  });

  it('counts a poison event without itemCount as one item', () => {
    const c = buildSessionCoverage(SESSION, [ev('agent_started', 0), ev('telemetry_upload_poisoned', 1, {})]);
    expect(c.upload.poisonedItems).toBe(1);
  });

  it('reports an interception on the network path instead of a backend rejection', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('telemetry_upload_blocked', 300, {
        reason: 'client_certificate_required',
        operation: 'agent/telemetry',
        statusCode: 403,
        pageTitle: 'Web App - Unavailable',
        serverCertIssuer: 'CN=Example Inspection Intermediate CA',
        firstBlockedAtUtc: at(290),
      }),
    ]);
    expect(c.upload.blocked).toBe(true);
    expect(c.upload.intercepted).toEqual({
      reason: 'client_certificate_required',
      firstBlockedAtUtc: at(290),
      pageTitle: 'Web App - Unavailable',
      serverCertIssuer: 'CN=Example Inspection Intermediate CA',
    });
    expect(c.gaps).toEqual([
      expect.stringContaining(`Telemetry uploads were intercepted from ${at(290)}: the platform answered "Client Certificate Required"`),
    ]);
    expect(c.gaps[0]).toContain('issued by "CN=Example Inspection Intermediate CA"');
    expect(c.gaps.join(' ')).not.toContain('permanent backend rejection');
  });

  it('names the foreign page and keeps a backend rejection as its own gap', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('telemetry_upload_blocked', 100, { reason: 'permanent 4xx' }),
      ev('telemetry_upload_blocked', 200, { reason: 'foreign_response', pageTitle: 'Gateway - Notification' }),
    ]);
    // No firstBlockedAtUtc on the event: fall back to the event's own timestamp.
    expect(c.upload.intercepted).toEqual({ reason: 'foreign_response', firstBlockedAtUtc: at(200), pageTitle: 'Gateway - Notification', serverCertIssuer: null });
    expect(c.gaps).toEqual([
      expect.stringContaining('blocked by a permanent backend rejection'),
      expect.stringContaining('something on the network path answered instead of the backend (page "Gateway - Notification")'),
    ]);
  });
});

describe('buildSessionCoverage — platform block', () => {
  const base = { ...SESSION, blockedAt: at(3600), blockedUntil: at(3600 + 86400) };

  it('reads an event-limit pause from the session record and says the silence after it proves nothing', () => {
    const c = buildSessionCoverage(
      { ...base, blockAction: 'Block', blockCause: 'event_limit', blockEventCount: 2553, blockEventThreshold: 2500 },
      [ev('agent_started', 5)],
    );
    expect(c.upload.platformBlock).toEqual({
      blockedAt: at(3600),
      blockedUntil: at(3600 + 86400),
      action: 'Block',
      cause: 'event_limit',
      eventCount: 2553,
      eventThreshold: 2500,
    });
    expect(c.gaps).toEqual([
      `Uploads were paused at ${at(3600)} until ${at(3600 + 86400)} by the platform's event limit (2553 events, limit 2500): no events reached the backend after that point while the pause lasted, so their absence proves nothing.`,
    ]);
  });

  it('says a kill removed the agent and keeps the device unmonitored', () => {
    const c = buildSessionCoverage({ ...base, blockAction: 'Kill', blockCause: 'operator' }, [ev('agent_started', 5)]);
    expect(c.gaps).toEqual([
      `Monitoring was ended at ${at(3600)} by the platform operator: the agent removed itself and the device stays unmonitored until ${at(3600 + 86400)}, so nothing after that point was observed.`,
    ]);
  });

  it('adds nothing for a session the platform never blocked', () => {
    const c = buildSessionCoverage(SESSION, [ev('agent_started', 5)]);
    expect(c.upload.platformBlock).toBeUndefined();
    expect(c.gaps).toEqual([]);
  });
});

describe('buildSessionCoverage — diagnostics package', () => {
  it('reports packaging counters and a truncation gap (no paths)', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('diagnostics_uploaded', 900, {
        blobName: 'x.zip',
        truncated: 'true',
        includedFiles: 412,
        includedBytes: 123456789,
        skippedFiles: 3,
        skippedByReason: { size: 2, total: 1, reparse: 0 },
        problemsByKind: { copy: 1 },
      }),
    ]);
    expect(c.diagnostics).toEqual({
      status: 'uploaded',
      truncated: true,
      includedFiles: 412,
      skippedFiles: 3,
      skippedByReason: { size: 2, total: 1 },
      problemsByKind: { copy: 1 },
    });
    expect(c.gaps).toEqual([
      'Diagnostics ZIP is truncated: 3 file(s) skipped by the packaging caps (size: 2, total: 1); the full list is in _TRUNCATED.txt inside the ZIP.',
      'Diagnostics packaging hit problems (copy: 1): those files are missing from the ZIP; package-manifest.txt names them.',
    ]);
  });

  it('reports a complete package with counters as no gap', () => {
    const c = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('diagnostics_uploaded', 900, { truncated: false, includedFiles: 40, includedBytes: 1000, skippedFiles: 0, skippedByReason: {}, problemsByKind: {} }),
    ]);
    expect(c.diagnostics).toEqual({ status: 'uploaded', truncated: false, includedFiles: 40, skippedFiles: 0 });
    expect(c.gaps).toEqual([]);
  });

  it('distinguishes a configuration skip from an upload failure', () => {
    const skipped = buildSessionCoverage(SESSION, [ev('agent_started', 0), ev('diagnostics_upload_failed', 900, { errorCode: 'diagnostics_skipped_mode_off' })]);
    expect(skipped.diagnostics).toEqual({ status: 'skipped', errorCode: 'diagnostics_skipped_mode_off' });
    expect(skipped.gaps).toEqual([expect.stringContaining('skipped by configuration (diagnostics_skipped_mode_off)')]);

    const failed = buildSessionCoverage(SESSION, [ev('agent_started', 0), ev('diagnostics_upload_failed', 900, { errorCode: 'upload_5xx' })]);
    expect(failed.diagnostics).toEqual({ status: 'failed', errorCode: 'upload_5xx' });
    expect(failed.gaps).toEqual([expect.stringContaining('Diagnostics upload failed (upload_5xx)')]);
  });

  it('lets a later upload win over an earlier failure (retry) and flags a collection that never finished', () => {
    const retried = buildSessionCoverage(SESSION, [
      ev('agent_started', 0),
      ev('diagnostics_upload_failed', 800, { errorCode: 'upload_5xx' }),
      ev('diagnostics_uploaded', 900, { blobName: 'x.zip' }),
    ]);
    expect(retried.diagnostics.status).toBe('uploaded');
    expect(retried.gaps).toEqual([]);

    const died = buildSessionCoverage(SESSION, [ev('agent_started', 0), ev('diagnostics_collecting', 800, { mode: 'Always' })]);
    expect(died.diagnostics.status).toBe('not_collected');
    expect(died.gaps).toEqual([expect.stringContaining('neither an upload nor a failure was reported')]);
  });
});

describe('buildSessionCoverage — apps without a terminal state', () => {
  // The shutdown emit of the termination handler: what was still in flight when the agent left.
  const shutdownSummary = ev('app_tracking_summary', 900, { installingNames: ['Suite'], downloadingNames: [], pendingNames: ['Other'] });

  it("names the apps still in flight in the agent's last summary on a terminal session", () => {
    const c = buildSessionCoverage({ startedAt: at(0), status: 'Succeeded' }, [
      ev('agent_started', 5),
      ev('app_tracking_summary', 300, { installingNames: ['Early'], downloadingNames: ['Later'] }),
      shutdownSummary,
    ]);
    expect(c.apps).toEqual({ stillInstalling: ['Suite'], stillDownloading: [] });
    expect(c.gaps).toEqual([expect.stringContaining('1 app(s) still installing when the agent stopped observing (Suite)')]);
  });

  it('reports nothing while the session is still live, even with apps in flight', () => {
    const c = buildSessionCoverage({ startedAt: at(0), status: 'InProgress' }, [ev('agent_started', 5), shutdownSummary]);
    expect(c.apps).toEqual({ stillInstalling: [], stillDownloading: [] });
    expect(c.gaps).toEqual([]);
  });

  it("stays silent when the last summary has nothing in flight (apps that never started are the starved rule's finding)", () => {
    const c = buildSessionCoverage({ startedAt: at(0), status: 'Failed' }, [
      ev('agent_started', 5),
      ev('app_tracking_summary', 900, { installingNames: [], pendingNames: ['Other'] }),
    ]);
    expect(c.apps).toEqual({ stillInstalling: [], stillDownloading: [] });
    expect(c.gaps).toEqual([]);
  });
});

describe('buildSessionCoverage — download progress reported less often', () => {
  it('names the start and the highest stage, so sparse progress does not read as lost data', () => {
    const c = buildSessionCoverage({ startedAt: at(0), status: 'InProgress' }, [
      ev('agent_started', 5),
      ev('download_progress_throttled', 3_000, { stage: '2', intervalSeconds: '30', liveStartSeconds: '60' }),
      ev('download_progress_throttled', 1_200, { stage: '1', intervalSeconds: '10', liveStartSeconds: '60' }),
    ]);
    expect(c.gaps).toEqual([
      `Download progress was reported less often from ${at(1_200)} on (long downloads, kept below the event limit): at most every 30 s per app, each download's first 60 s still every 3 s. Sparse download_progress after that point is by design, not missing data.`,
    ]);
  });

  it('stays silent for a session that was never throttled', () => {
    expect(buildSessionCoverage(SESSION, [ev('agent_started', 5)]).gaps).toEqual([]);
  });
});

describe('buildSessionCoverage — scripts without a terminal state', () => {
  // Shape of session 2ebcd480: the session's last event was a platform script's start line.
  // There is no shutdown summary for scripts — the stream itself is the evidence.
  const started = (policyId: string, at: number, scriptType = 'platform') => ev('script_started', at, { policyId, scriptType });
  const finished = (policyId: string, at: number, scriptType = 'platform') => ev('script_completed', at, { policyId, scriptType, exitCode: '0' });

  it('names the scripts whose start line never got a result on a terminal session', () => {
    const c = buildSessionCoverage({ startedAt: at(0), status: 'Succeeded' }, [
      ev('agent_started', 5),
      started('p-a', 900), finished('p-a', 903),
      started('p-b', 904), ev('script_failed', 907, { policyId: 'p-b', scriptType: 'platform' }),
      started('p-last', 910),
    ]);
    expect(c.scripts).toEqual({ stillRunning: [{ policyId: 'p-last', scriptType: 'platform' }] });
    expect(c.gaps).toEqual([expect.stringContaining('1 script(s) still running when the agent stopped observing (platform p-last)')]);
  });

  it('reports nothing while the session is still live, even with a script in flight', () => {
    const c = buildSessionCoverage({ startedAt: at(0), status: 'InProgress' }, [ev('agent_started', 5), started('p-last', 910)]);
    expect(c.scripts).toEqual({ stillRunning: [] });
    expect(c.gaps).toEqual([]);
  });

  it('a start after its own earlier result is a second run and counts as still running; snake_case keys are read too', () => {
    const c = buildSessionCoverage({ startedAt: at(0), status: 'Failed' }, [
      ev('agent_started', 5),
      finished('r1', 100, 'remediation'),
      ev('script_started', 200, { policy_id: 'r1', script_type: 'remediation' }),
    ]);
    expect(c.scripts).toEqual({ stillRunning: [{ policyId: 'r1', scriptType: 'remediation' }] });
    expect(c.gaps).toHaveLength(1);
  });
});

describe('buildSessionCoverage — device clock steps', () => {
  // Payload as the agent's System event log watcher writes it: signed timeDeltaMs (NewTime − OldTime),
  // the Kernel-General reason code with its text, the setting process as a device path, and the
  // record's creation time (the moment after the step) as the event time.
  const SVCHOST = '\\Device\\HarddiskVolume3\\Windows\\System32\\svchost.exe';
  const step = (offsetSec: number, timeDeltaMs: unknown, reason: number) =>
    ev('system_clock_changed', offsetSec, {
      timeDeltaMs,
      reason,
      reasonText: reason === 1 ? 'application_set' : reason === 2 ? 'hardware_clock_sync' : 'unknown',
      backfilled: true,
      newTime: at(offsetSec),
      ...(typeof timeDeltaMs === 'number' ? { oldTime: at(offsetSec - timeDeltaMs / 1000) } : {}),
      recordId: 444,
      timeCreated: at(offsetSec),
      ...(reason === 1 ? { processName: SVCHOST, processId: 12008 } : {}),
    }, { severity: 'Warning' });
  const H = 3_600_000;

  it('reads a correction that set the clock back: earlier times are too late — a line of its own, never a gap', () => {
    const c = buildSessionCoverage(SESSION, [ev('agent_started', 5), step(600, -32_404_677, 1)]);
    expect(c.clockSteps).toEqual([
      'System clock set back 9h 00m at 2026-09-03T15:10:00Z (application_set by svchost.exe): rows the device stamped ' +
        'before this step, including rows read back from logs later, show times about 9h 00m too late; take the step ' +
        'off for their real time.',
    ]);
    expect(c.gaps).toEqual([]);
  });

  it('reads a correction that set the clock forward: earlier times are too early', () => {
    const [line] = buildSessionCoverage(SESSION, [step(600, H + 3_100, 1)]).clockSteps ?? [];
    expect(line).toBe(
      'System clock set forward 1h 00m at 2026-09-03T15:10:00Z (application_set by svchost.exe): rows the device stamped ' +
        'before this step, including rows read back from logs later, show times about 1h 00m too early; add the step ' +
        'for their real time.',
    );
  });

  it('names clamped rows only when the step reaches beyond what ingest keeps (24 h ahead, 7 days behind)', () => {
    const lines = buildSessionCoverage(SESSION, [
      step(100, -24 * H, 1),
      step(200, -24 * H - 1_000, 1),
      step(300, 168 * H, 1),
      step(400, 168 * H + 1_000, 1),
    ]).clockSteps ?? [];
    const clamped = lines.map((l) => l.includes('timestampClamped=true'));
    expect(clamped).toEqual([false, true, false, true]);
    expect(lines[1]).toContain("Rows with timestampClamped=true show their arrival time instead (originalTimestamp keeps the device's).");
    expect(lines[3]).toContain('set forward 168h 00m');
  });

  it('reads a forward sync from the firmware clock as sleep or power-off: time that really passed', () => {
    const c = buildSessionCoverage(SESSION, [step(600, 18 * H + 25 * 60_000, 2)]);
    expect(c.clockSteps).toEqual([
      'System clock moved forward 18h 25m at 2026-09-03T15:10:00Z (hardware_clock_sync): the device slept or was off, ' +
        'so this time really passed; the step alone does not make the times around it wrong.',
    ]);
  });

  it('does not guess the wrong side of a backward firmware sync or a step with an unknown reason', () => {
    const lines = buildSessionCoverage(SESSION, [step(100, -(2 * H + 10 * 60_000), 2), step(200, 6 * 60_000 + 5_000, 3)]).clockSteps;
    expect(lines).toEqual([
      'System clock set back 2h 10m at 2026-09-03T15:01:40Z (hardware_clock_sync): the rows on one side of this step ' +
        'show times about 2h 10m off; the step alone does not say which side.',
      'System clock set forward 6m 05s at 2026-09-03T15:03:20Z (unknown): the rows on one side of this step show ' +
        'times about 6m 05s off; the step alone does not say which side.',
    ]);
  });

  it('starts at 5 minutes, the agent\'s Warning threshold, and skips a step without a usable delta', () => {
    const c = buildSessionCoverage(SESSION, [
      step(100, -(5 * 60_000 - 1), 1),
      step(200, 5 * 60_000, 1),
      step(300, 'not-a-number', 1),
      ev('system_clock_changed', 400, { reason: 1, reasonText: 'application_set' }),
    ]);
    expect(c.clockSteps).toEqual([expect.stringContaining('System clock set forward 5m 00s at 2026-09-03T15:03:20Z')]);
    expect(buildSessionCoverage(SESSION, [step(100, -(5 * 60_000 - 1), 1)])).not.toHaveProperty('clockSteps');
  });

  it('reads string payloads and falls back to the reason code; no process, no "by"', () => {
    const [line] = buildSessionCoverage(SESSION, [
      ev('system_clock_changed', 600, { timeDeltaMs: '-28800000', reason: '1' }),
    ]).clockSteps ?? [];
    expect(line).toMatch(/^System clock set back 8h 00m at 2026-09-03T15:10:00Z \(application_set\): rows the device stamped/);
  });

  it('lists five steps earliest first, then counts the rest with the call that lists them', () => {
    const steps = [7, 1, 6, 2, 5, 3, 4].map((n) => step(n * 100, -(n * H), 1));
    const lines = buildSessionCoverage(SESSION, steps).clockSteps ?? [];
    expect(lines).toHaveLength(6);
    expect(lines.slice(0, 5).map((l) => /set back (\d+)h/.exec(l)?.[1])).toEqual(['1', '2', '3', '4', '5']);
    expect(lines[5]).toBe(
      '2 more clock step(s) of 5 minutes or more: query_events(mode="timeline", sessionId, eventType="system_clock_changed").',
    );
  });
});

describe('coverage wiring', () => {
  it('SUMMARY_EVENT_FIELDS carries every coverage slice, as data.<key> entries only', () => {
    const fields = SUMMARY_EVENT_FIELDS.split(',');
    for (const f of COVERAGE_EVENT_FIELDS.split(',')) {
      expect(f.startsWith('data.')).toBe(true);
      expect(fields).toContain(f);
    }
    // The scripts block also reads scriptType/script_type — they ride in the summary's own
    // list for the benign-detection guard, so pin them here rather than duplicating them.
    expect(fields).toContain('data.scriptType');
    expect(fields).toContain('data.script_type');
    expect(fields).not.toContain('data');
  });

  it('every coverage event type is read by the builder (no dead member)', () => {
    // A type in the set that the fold never consults would be a maintenance trap: keep the
    // set equal to what the builder actually switches on.
    const consulted = [
      'agent_started', 'agent_late_start', 'historic_ime_replay_detected', 'ime_tracker_degraded', 'ime_pattern_hits',
      'collector_degraded', 'spool_pressure_detected', 'telemetry_upload_poisoned', 'telemetry_upload_blocked',
      'ingress_backpressure', 'disk_space_low', 'diagnostics_collecting', 'diagnostics_uploaded', 'diagnostics_upload_failed',
      'app_tracking_summary', 'download_progress_throttled',
      'script_started', 'script_completed', 'script_failed', 'system_clock_changed',
    ];
    expect([...COVERAGE_EVENT_TYPES].sort()).toEqual([...consulted].sort());
  });
});

#nullable enable
using System;
using AutopilotMonitor.DecisionCore.Engine;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Agent.V2.Core.Transport
{
    /// <summary>In which phase of the run the agent left the preferred address.</summary>
    public static class EndpointFallbackPhase
    {
        /// <summary>The first config fetch of the process decided it.</summary>
        public const string Startup = "startup";

        /// <summary>The preferred address stopped answering while the agent was running.</summary>
        public const string MidRun = "mid_run";
    }

    /// <summary>The agent uses its fallback address: why, in which phase it switched, and when.</summary>
    public sealed class EndpointFallback
    {
        public EndpointFallback(string reason, string phase, string? detail, DateTime atUtc, string? serverCertIssuer = null)
        {
            Reason = reason;
            Phase = phase;
            Detail = detail;
            AtUtc = atUtc;
            ServerCertIssuer = serverCertIssuer;
        }

        /// <summary>A value of <see cref="EndpointFallbackReason"/>.</summary>
        public string Reason { get; }

        /// <summary>A value of <see cref="EndpointFallbackPhase"/>.</summary>
        public string Phase { get; }

        /// <summary>What the failed call hit, in one short line; null when there is nothing to add.</summary>
        public string? Detail { get; }

        public DateTime AtUtc { get; }

        /// <summary>
        /// Issuer of the server certificate presented last on the way to the preferred address,
        /// whatever the verdict on it; null when the agent saw none there. Together with the
        /// preferred address it lets the reader of the record judge whether something else answered.
        /// </summary>
        public string? ServerCertIssuer { get; }
    }

    /// <summary>
    /// The backend address the process talks to. Every backend client asks it for each call, so a
    /// switch changes the address without rebuilding a client or a connection pool.
    /// <para>
    /// With a fallback address the selector starts undecided and the first config fetch decides
    /// (<c>BackendApiClient.GetAgentConfigAsync</c>). After that the address changes at most once,
    /// from the preferred to the fallback address and never back: the next process start tries
    /// the preferred address again. An address the config named
    /// (<see cref="UseTarget"/>) ends both rules for the run.
    /// </para>
    /// </summary>
    public sealed class BackendEndpointSelector
    {
        /// <summary>
        /// A running agent tries its pending call at the fallback address once calls at the
        /// preferred address have gone without an answer of the backend for this long: the first
        /// failed call starts the time, a later one that finds it expired gets the try. A batch is
        /// retried within two seconds, so a count of failed calls would let one short network blip
        /// move the whole run. The same time lies between two tries: without a network every call
        /// would otherwise be sent twice.
        /// </summary>
        internal static readonly TimeSpan MidRunMinOutage = TimeSpan.FromSeconds(20);

        private readonly object _gate = new object();
        private readonly IClock _clock;
        private readonly string _preferred;
        private readonly string? _fallbackBaseUrl;
        private readonly ServerCertificateObserver? _serverCertificates;

        private string _current;
        private bool _settled;
        private EndpointFallback? _fallback;
        private string? _lastFailedStartRound;
        private DateTime? _failingSinceUtc;

        /// <summary>
        /// Raised once, when a running agent moved to the fallback address. A fallback at start
        /// raises nothing: the caller reads <see cref="Fallback"/> after the first config fetch.
        /// </summary>
        public event Action<EndpointFallback>? SwitchedMidRun;

        /// <param name="preferredBaseUrl">The address to use.</param>
        /// <param name="fallbackBaseUrl">
        /// The address to use when the preferred one does not work; null for a single address,
        /// which is settled from the start.
        /// </param>
        /// <param name="serverCertificates">
        /// The observer of the backend handlers; with it a fallback record names the issuer the
        /// preferred address presented.
        /// </param>
        public BackendEndpointSelector(
            string preferredBaseUrl,
            string? fallbackBaseUrl = null,
            IClock? clock = null,
            ServerCertificateObserver? serverCertificates = null)
        {
            if (string.IsNullOrEmpty(preferredBaseUrl))
                throw new ArgumentException("baseUrl is mandatory.", nameof(preferredBaseUrl));

            _preferred = Normalize(preferredBaseUrl);
            var fallback = string.IsNullOrEmpty(fallbackBaseUrl) ? null : Normalize(fallbackBaseUrl!);
            _fallbackBaseUrl = fallback != null && !SameAddress(fallback, _preferred) ? fallback : null;
            _clock = clock ?? SystemClock.Instance;
            _serverCertificates = serverCertificates;
            _current = _preferred;
            _settled = _fallbackBaseUrl == null;
        }

        public string Preferred => _preferred;

        /// <summary>Null when the agent has a single address.</summary>
        public string? FallbackBaseUrl => _fallbackBaseUrl;

        /// <summary>The address a call made now goes to, without a trailing slash.</summary>
        public string Current
        {
            get { lock (_gate) return _current; }
        }

        /// <summary>Set while the agent uses the fallback address because the preferred one did not work.</summary>
        public EndpointFallback? Fallback
        {
            get { lock (_gate) return _fallback; }
        }

        /// <summary>
        /// Calls <paramref name="listener"/> once with the fallback of this process: at once when
        /// one is recorded, otherwise when a running agent moves; never for a run that stays on
        /// the preferred address. For a caller that starts after the first config fetch made the
        /// choice: a fallback at start raises nothing.
        /// </summary>
        public void NotifyFallback(Action<EndpointFallback> listener)
        {
            EndpointFallback? recorded;
            lock (_gate)
            {
                // Under the lock that records a move: a move is either seen here or finds the listener.
                recorded = _fallback;
                if (recorded == null) SwitchedMidRun += listener;
            }

            if (recorded != null) listener(recorded);
        }

        /// <summary>True until the first config fetch chose between the two addresses.</summary>
        public bool AwaitsStartDecision
        {
            get { lock (_gate) return !_settled; }
        }

        /// <summary>The backend answered at the preferred address: it holds unless it fails later in the run.</summary>
        public void SettleOnPreferred()
        {
            lock (_gate)
            {
                if (_settled) return;
                _settled = true;
            }
        }

        /// <summary>
        /// The backend answered at the fallback address after the preferred one did not. False when
        /// the choice was already made.
        /// </summary>
        public bool SettleOnFallback(string reason, string? detail)
        {
            lock (_gate)
            {
                if (_settled || _fallbackBaseUrl == null) return false;
                _settled = true;
                _current = _fallbackBaseUrl;
                _fallback = new EndpointFallback(reason, EndpointFallbackPhase.Startup, detail, _clock.UtcNow, PreferredIssuer());
                return true;
            }
        }

        /// <summary>
        /// Neither address proved itself in a round of the first config fetch. Kept as the detail
        /// of <see cref="SettleUnreachable"/>, so the record says what each address answered last.
        /// </summary>
        public void RememberFailedStartRound(string? preferredReason, string? fallbackReason)
        {
            lock (_gate)
            {
                if (_settled) return;
                _lastFailedStartRound = $"preferred: {preferredReason ?? "unknown"}; fallback: {fallbackReason ?? "unknown"}";
            }
        }

        /// <summary>
        /// No address answered at start. The run stays with the fallback address, where every
        /// earlier agent reported, so its behaviour without a backend is the known one.
        /// </summary>
        public bool SettleUnreachable()
        {
            string? detail;
            lock (_gate) detail = _lastFailedStartRound;
            return SettleOnFallback(EndpointFallbackReason.Unreachable, detail);
        }

        /// <summary>
        /// The config named another address and it proved itself. Not a fallback: the record is
        /// kept only when the target is the fallback address the agent already stood on.
        /// </summary>
        public void UseTarget(string target)
        {
            if (string.IsNullOrEmpty(target)) throw new ArgumentException("target is mandatory.", nameof(target));
            var normalized = Normalize(target);
            lock (_gate)
            {
                if (!SameAddress(normalized, _current)) _fallback = null;
                _current = normalized;
                _settled = true;
                _failingSinceUtc = null;
            }
        }

        /// <summary>
        /// True while a failure at <paramref name="baseUrl"/> can still move the run to the
        /// fallback address: it is the preferred address, the run stands on it, and a fallback exists.
        /// </summary>
        public bool CanFallBackFrom(string baseUrl)
        {
            lock (_gate) return CanFallBackFromLocked(baseUrl);
        }

        /// <summary>The backend answered a call at <paramref name="baseUrl"/>: an outage there is over.</summary>
        public void NoteBackendAnswer(string baseUrl)
        {
            lock (_gate)
            {
                if (SameAddress(baseUrl, _preferred)) _failingSinceUtc = null;
            }
        }

        /// <summary>
        /// A call at <paramref name="baseUrl"/> ended without an answer of the backend. Returns the
        /// fallback address when the caller should repeat that call there now, else null. A try
        /// that fails there as well changes nothing: the next one is offered
        /// <see cref="MidRunMinOutage"/> later.
        /// </summary>
        public string? NoteNoBackendAnswer(string baseUrl)
        {
            lock (_gate)
            {
                if (!CanFallBackFromLocked(baseUrl)) return null;

                var now = _clock.UtcNow;
                if (_failingSinceUtc == null) _failingSinceUtc = now;
                if (now - _failingSinceUtc.Value < MidRunMinOutage) return null;

                _failingSinceUtc = now;   // the time until the next try
                return _fallbackBaseUrl;
            }
        }

        /// <summary>
        /// The repeated call got an answer of the backend at the fallback address, which now holds
        /// for the rest of the run. True when the run stands on the fallback address afterwards,
        /// whichever call moved it.
        /// </summary>
        public bool SwitchToFallbackMidRun(string reason, string? detail)
        {
            EndpointFallback moved;
            lock (_gate)
            {
                if (_fallbackBaseUrl == null) return false;
                if (SameAddress(_current, _fallbackBaseUrl)) return true;
                if (!SameAddress(_current, _preferred)) return false;

                _current = _fallbackBaseUrl;
                _settled = true;
                _fallback = moved = new EndpointFallback(reason, EndpointFallbackPhase.MidRun, detail, _clock.UtcNow, PreferredIssuer());
            }

            try { SwitchedMidRun?.Invoke(moved); }
            catch { /* a listener never breaks the call that moved the run */ }
            return true;
        }

        /// <summary>
        /// The fallback address when <paramref name="baseUrl"/> is the preferred one, whatever has
        /// been decided; otherwise null. For a call that has to get out even before the choice is
        /// made. There is no way back from the fallback address.
        /// </summary>
        public string? FallbackFor(string baseUrl) =>
            _fallbackBaseUrl != null && SameAddress(baseUrl, _preferred) ? _fallbackBaseUrl : null;

        private bool CanFallBackFromLocked(string baseUrl) =>
            _fallbackBaseUrl != null
            && _settled
            && SameAddress(baseUrl, _preferred)
            && SameAddress(_current, _preferred);

        private string? PreferredIssuer() =>
            _serverCertificates != null && Uri.TryCreate(_preferred, UriKind.Absolute, out var preferred)
                ? _serverCertificates.IssuerFor(preferred.Host)
                : null;

        private static string Normalize(string baseUrl) => baseUrl.Trim().TrimEnd('/');

        private static bool SameAddress(string? left, string? right) =>
            left != null && right != null
            && string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    }
}

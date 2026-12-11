using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Service for managing bootstrap sessions (OOBE pre-enrollment agent deployment).
    /// Delegates storage operations to IBootstrapRepository while keeping
    /// caching, short code generation, and business logic.
    /// </summary>
    public class BootstrapSessionService
    {
        private readonly IBootstrapRepository _bootstrapRepo;
        private readonly ILogger<BootstrapSessionService> _logger;
        private readonly IMemoryCache _cache;

        // Charset for short codes: no ambiguous chars (0/O, 1/l/I)
        private const string ShortCodeCharset = "23456789abcdefghjkmnpqrstuvwxyz";
        private const int ShortCodeLength = 6;

        // How long a token stays remembered as valid if no revocation is heard of (see
        // RevalidateRememberedTokens for the revocations that are).
        private static readonly TimeSpan TokenCacheDuration = TimeSpan.FromSeconds(60);

        // How long a refusal is remembered. A refusal is final: an unknown, revoked or expired token
        // never becomes valid. The lifetime only bounds the memory a stream of made-up tokens takes.
        private static readonly TimeSpan RefusalCacheDuration = TimeSpan.FromSeconds(10);

        /// <summary>
        /// What storage answered for a token (null: refused) and the generation that was current when
        /// that read began.
        /// </summary>
        private sealed record RememberedToken(BootstrapSession? Session, long Generation);

        // Counts the revocations this process has heard of. A remembered answer is used only while the
        // generation it was read in is still the current one.
        private long _generation;

        // Environment.TickCount64 until which a token remembered as valid in the current generation lives.
        private long _validRememberedUntil;

        /// <summary>
        /// Where a revocation tells the other processes to validate their remembered tokens again.
        /// A property, so a test hands its own in.
        /// </summary>
        internal ICacheSignals Signals { get; init; } = CacheSignals.Process;

        public BootstrapSessionService(
            IBootstrapRepository bootstrapRepo,
            ILogger<BootstrapSessionService> logger,
            IMemoryCache cache)
        {
            _bootstrapRepo = bootstrapRepo;
            _logger = logger;
            _cache = cache;
        }

        /// <summary>
        /// Creates a new bootstrap session with a unique short code and token.
        /// </summary>
        public async Task<BootstrapSession> CreateAsync(string tenantId, int validityHours, string createdByUpn, string label)
        {
            // Clamp validity to 1–168 hours (1 week max)
            validityHours = Math.Max(1, Math.Min(168, validityHours));

            var now = DateTime.UtcNow;
            var token = Guid.NewGuid().ToString();

            // Generate unique short code with collision guard
            string? shortCode = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                shortCode = GenerateShortCode();

                var session = new BootstrapSession
                {
                    TenantId = tenantId,
                    ShortCode = shortCode,
                    Token = token,
                    CreatedAt = now,
                    ExpiresAt = now.AddHours(validityHours),
                    CreatedByUpn = createdByUpn,
                    IsRevoked = false,
                    UsageCount = 0,
                    Label = label ?? ""
                };

                var created = await _bootstrapRepo.CreateBootstrapSessionAsync(session);
                if (created)
                {
                    _logger.LogInformation("Created bootstrap session {ShortCode} for tenant {TenantId}, expires {ExpiresAt}",
                        shortCode, tenantId, session.ExpiresAt);
                    return session;
                }

                _logger.LogWarning("Bootstrap short code collision on attempt {Attempt}: {Code}", attempt + 1, shortCode);
                shortCode = null;
            }

            throw new InvalidOperationException("Failed to generate unique short code after 5 attempts");
        }

        /// <summary>
        /// Lists bootstrap sessions for a tenant (includes active and recently expired/revoked).
        /// </summary>
        public async Task<List<BootstrapSession>> ListAsync(string tenantId)
        {
            return await _bootstrapRepo.GetBootstrapSessionsAsync(tenantId);
        }

        /// <summary>
        /// Revokes a bootstrap session owned by <paramref name="tenantId"/>. Already-running agents with
        /// the token will be rejected on next request. Codes owned by another tenant are reported as
        /// not found (false) — the repository enforces ownership against the CodeLookup partition.
        /// </summary>
        public async Task<bool> RevokeAsync(string tenantId, string shortCode)
        {
            // A change is assumed until the repository says there was none: a revoke that throws may
            // have stored the first of its two writes.
            var changed = true;
            try
            {
                changed = await _bootstrapRepo.RevokeBootstrapSessionAsync(tenantId, shortCode);
                if (changed)
                {
                    _logger.LogInformation("Revoked bootstrap session {ShortCode} for tenant {TenantId}", shortCode, tenantId);
                }
                return changed;
            }
            finally
            {
                // Only now, with the revocation stored. Told any earlier, a validation running at
                // that moment reads the still valid row and this process remembers it as valid again.
                if (changed)
                {
                    RevalidateRememberedTokens();
                    await Signals.RaiseAsync(CacheSignalArea.BootstrapTokens, tenantId);
                }
            }
        }

        /// <summary>
        /// Makes this process ask storage again for every token it remembers before it uses the
        /// remembered answer once more; true when it remembered a token as valid. Called after a
        /// revocation: here, and through the change signal on every other process (which names
        /// neither code nor token). Nothing is removed from the shared memory cache, and no
        /// remembered answer is replaced by "no answer": until storage has answered again the token is
        /// not admitted, so a revoked token cannot pass in between. The answer of a read that was
        /// already running is not remembered as current either: it may show the row from before the
        /// revocation.
        /// </summary>
        internal bool RevalidateRememberedTokens()
        {
            Interlocked.Increment(ref _generation);
            return Interlocked.Exchange(ref _validRememberedUntil, 0) > Environment.TickCount64;
        }

        /// <summary>
        /// Validates a bootstrap code (anonymous; called by GetBootstrapScriptFunction
        /// in-process and by the legacy validate endpoint / Next.js /go route).
        /// Returns the session if the code is valid and not expired/revoked.
        /// </summary>
        public async Task<BootstrapSession?> ValidateCodeAsync(string shortCode)
        {
            var session = await _bootstrapRepo.GetBootstrapSessionByCodeAsync(shortCode);
            if (session == null) return null;

            // Increment usage count (fire-and-forget)
            _ = _bootstrapRepo.IncrementBootstrapUsageAsync(shortCode);

            return session;
        }

        /// <summary>
        /// Validates a bootstrap token (called by SecurityValidator on every agent request with X-Bootstrap-Token).
        /// A valid token is remembered for 60 seconds and a refusal for 10, both only until this
        /// process hears of a revocation (<see cref="RevalidateRememberedTokens"/>). A storage error
        /// propagates: the caller refuses the request, and nothing is remembered.
        /// </summary>
        public async Task<BootstrapSession?> ValidateTokenAsync(string token)
        {
            var cacheKey = $"bootstrap-token:{token}";

            // Read before the storage read below begins: its answer counts for this generation, also
            // when a revocation is heard of while it runs.
            var generation = Volatile.Read(ref _generation);

            if (_cache.TryGetValue(cacheKey, out RememberedToken? remembered)
                && remembered != null
                && remembered.Generation == generation)
            {
                if (remembered.Session == null)
                    return null;

                if (!remembered.Session.IsRevoked && remembered.Session.ExpiresAt > DateTime.UtcNow)
                    return remembered.Session;

                // Expired since it was remembered: storage decides.
            }

            var session = await _bootstrapRepo.ValidateBootstrapTokenAsync(token);

            if (session == null)
            {
                _cache.Set(cacheKey, new RememberedToken(null, generation), RefusalCacheDuration);
                return null;
            }

            _cache.Set(cacheKey, new RememberedToken(session, generation), TokenCacheDuration);
            if (generation == Volatile.Read(ref _generation))
                NoteValidRemembered();
            return session;
        }

        private void NoteValidRemembered()
        {
            var until = Environment.TickCount64 + (long)TokenCacheDuration.TotalMilliseconds;
            long seen;
            do
            {
                seen = Volatile.Read(ref _validRememberedUntil);
            }
            while (seen < until && Interlocked.CompareExchange(ref _validRememberedUntil, until, seen) != seen);
        }

        private static string GenerateShortCode()
        {
            var bytes = new byte[ShortCodeLength];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            var chars = new char[ShortCodeLength];
            for (int i = 0; i < ShortCodeLength; i++)
            {
                chars[i] = ShortCodeCharset[bytes[i] % ShortCodeCharset.Length];
            }
            return new string(chars);
        }
    }
}

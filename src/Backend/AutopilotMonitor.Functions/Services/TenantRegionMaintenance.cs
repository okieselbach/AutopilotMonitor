using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>A tenant a check changed the not-found mark of, as the ops event names it.</summary>
    public sealed record EntraTenantRef(string TenantId, string? Domain);

    /// <summary>
    /// What a check against Entra found; <see cref="Unchecked"/> tenants were left when the budget ran out. The two
    /// lists name the tenants behind <see cref="NewlyNotFound"/> and <see cref="FoundAgain"/>.
    /// </summary>
    public sealed record EntraTenantCheckResult(
        int Checked, int Found, int NotFound, int NewlyNotFound, int FoundAgain, int Failed, int Unchecked, long DurationMs,
        IReadOnlyList<EntraTenantRef> NewlyNotFoundTenants, IReadOnlyList<EntraTenantRef> FoundAgainTenants);

    /// <summary>
    /// Keeps what Microsoft Entra's public sign-in metadata says about each tenant on its row: the region, and
    /// whether Entra still knows the tenant at all (<see cref="TenantConfiguration.EntraTenantNotFoundSince"/>).
    /// <see cref="RunAsync"/> fills the rows without a region inside the 2-hourly maintenance run (a new tenant
    /// gets its region with the first login); <see cref="CheckAllTenantsAsync"/> is the Global Admin button that
    /// asks about every tenant. Only a change of what the row says is logged: the timer lands on a fresh
    /// instance almost every run, so the stored mark is what keeps a dead tenant from repeating its warning (D-453).
    /// Every check writes an <c>EntraTenantCheckCompleted</c> ops event; the fill writes one only when it changed a mark.
    /// </summary>
    public class TenantRegionMaintenance
    {
        internal static readonly TimeSpan AttemptBudget = TimeSpan.FromSeconds(3);

        /// <summary>Bounds the first run, which has every existing tenant to fill; the next run continues.</summary>
        internal static readonly TimeSpan RunBudget = TimeSpan.FromMinutes(2);

        /// <summary>Bounds the button's check, well inside the HTTP request it runs in; the rest counts as unchecked.</summary>
        internal static readonly TimeSpan CheckBudget = TimeSpan.FromSeconds(100);

        /// <summary>Lookups the button's check runs at once: about 550 tenants then take seconds, not minutes.</summary>
        internal const int CheckParallelism = 8;

        private const string BackupSource = "maintenance";
        private const string FillTrigger = "maintenance run";
        private const string FillTriggeredBy = "System.Maintenance";
        private const string CheckTrigger = "Check Now";

        private readonly IConfigRepository _configRepository;
        private readonly TenantConfigurationService _tenantConfigService;
        private readonly IEntraTenantRegionLookup _lookup;
        private readonly OpsEventService _opsEvents;
        private readonly ILogger<TenantRegionMaintenance> _logger;
        private readonly TimeProvider _time;

        // One check per instance at a time (the service is a singleton); a second press gets a 409.
        private int _checkRunning;

        public TenantRegionMaintenance(
            IConfigRepository configRepository,
            TenantConfigurationService tenantConfigService,
            IEntraTenantRegionLookup lookup,
            OpsEventService opsEvents,
            ILogger<TenantRegionMaintenance> logger)
            : this(configRepository, tenantConfigService, lookup, opsEvents, logger, TimeProvider.System)
        {
        }

        internal TenantRegionMaintenance(
            IConfigRepository configRepository,
            TenantConfigurationService tenantConfigService,
            IEntraTenantRegionLookup lookup,
            OpsEventService opsEvents,
            ILogger<TenantRegionMaintenance> logger,
            TimeProvider time)
        {
            _configRepository = configRepository;
            _tenantConfigService = tenantConfigService;
            _lookup = lookup;
            _opsEvents = opsEvents;
            _logger = logger;
            _time = time;
        }

        /// <summary>
        /// Asks Entra about every row without a region that is not marked as unknown to Entra, newest first. A
        /// marked tenant is settled until it answers again in a check or one of its users signs in. Returns how many
        /// tenants received a region; a tenant without answer or with a failing write is reported, and a failing
        /// scan of the tenant configurations throws, because then no tenant was asked.
        /// </summary>
        public async Task<int> RunAsync(MaintenanceTaskReporter report)
        {
            var configs = await _configRepository.GetAllTenantConfigurationsAsync().ConfigureAwait(false);
            var due = configs
                .Where(c => IsLiveRow(c)
                            && string.IsNullOrEmpty(c.TenantRegionScope)
                            && c.EntraTenantNotFoundSince == null)
                // The newest first: a fresh signup whose first-login lookup failed is not stuck behind the backfill.
                .OrderByDescending(c => c.OnboardedAt ?? DateTime.MinValue)
                .ToArray();

            var started = _time.GetUtcNow();
            var tally = new Tally();
            for (var i = 0; i < due.Length; i++)
            {
                if (_time.GetUtcNow() - started >= RunBudget)
                {
                    _logger.LogWarning(
                        "Entra tenant region fill stopped after {Budget}: {Remaining} tenant(s) left for the next run",
                        RunBudget, due.Length - i);
                    report.Count("left for the next run", due.Length - i);
                    break;
                }

                await CheckOneAsync(due[i], tally, report).ConfigureAwait(false);
            }

            LogFailures(tally);
            report.Count("regions written", tally.RegionsWritten);
            // Silent unless a mark changed: the fill runs every 2 hours and mostly finds nothing to do.
            if (tally.NewlyNotFound + tally.FoundAgain > 0)
            {
                await _opsEvents.RecordEntraTenantCheckCompletedAsync(
                    ResultOf(tally, unasked: 0, started), FillTrigger, FillTriggeredBy).ConfigureAwait(false);
            }
            return tally.RegionsWritten;
        }

        /// <summary>
        /// The Global Admin check: asks Entra about every tenant row except the offboarding tombstone, marked ones
        /// included, <see cref="CheckParallelism"/> at a time within <see cref="CheckBudget"/>. Null while a check
        /// already runs on this instance. A failing scan throws to the caller; a failing tenant only counts. Every
        /// check writes its ops event, so the operator reads afterwards what it did and who asked.
        /// </summary>
        public async Task<EntraTenantCheckResult?> CheckAllTenantsAsync(string triggeredBy)
        {
            if (Interlocked.Exchange(ref _checkRunning, 1) == 1)
                return null;

            try
            {
                var started = _time.GetUtcNow();
                var configs = await _configRepository.GetAllTenantConfigurationsAsync().ConfigureAwait(false);
                var due = configs.Where(IsLiveRow).ToArray();

                var tally = new Tally();
                var unasked = 0;
                await Parallel.ForEachAsync(
                    due,
                    new ParallelOptions { MaxDegreeOfParallelism = CheckParallelism },
                    async (row, _) =>
                    {
                        if (_time.GetUtcNow() - started >= CheckBudget)
                        {
                            Interlocked.Increment(ref unasked);
                            return;
                        }

                        await CheckOneAsync(row, tally).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                if (unasked > 0)
                {
                    _logger.LogWarning(
                        "Entra tenant check stopped after {Budget}: {Unchecked} tenant(s) left unchecked", CheckBudget, unasked);
                }

                LogFailures(tally);
                var result = ResultOf(tally, unasked, started);
                await _opsEvents.RecordEntraTenantCheckCompletedAsync(result, CheckTrigger, triggeredBy).ConfigureAwait(false);
                return result;
            }
            finally
            {
                Volatile.Write(ref _checkRunning, 0);
            }
        }

        private EntraTenantCheckResult ResultOf(Tally tally, int unasked, DateTimeOffset started) => new(
            tally.Checked, tally.Found, tally.NotFound, tally.NewlyNotFound, tally.FoundAgain, tally.Failed, unasked,
            (long)(_time.GetUtcNow() - started).TotalMilliseconds,
            tally.NewlyNotFoundTenants, tally.FoundAgainTenants);

        private static bool IsLiveRow(TenantConfiguration c)
            => !string.IsNullOrEmpty(c.TenantId) && !TenantOffboardFunction.IsOffboardingTombstone(c);

        /// <summary>
        /// Asks Entra about one tenant and brings its row in line with the answer. Logs only a change of the mark;
        /// a lookup without answer or a failing write only counts, and goes to <paramref name="report"/> when the
        /// caller passes one (the sequential fill does; the button's parallel check does not). Never throws.
        /// </summary>
        private async Task CheckOneAsync(TenantConfiguration scanned, Tally tally, MaintenanceTaskReporter? report = null)
        {
            var tenantId = scanned.TenantId;
            tally.CountChecked();
            try
            {
                EntraTenantRegionLookupResult lookup;
                using (var budget = new CancellationTokenSource(AttemptBudget))
                    lookup = await _lookup.LookupAsync(tenantId, budget.Token).ConfigureAwait(false);

                if (lookup.Region is { } region)
                {
                    tally.CountFound();
                    DateTime? endedEpisode = null;
                    var update = await _tenantConfigService.UpdateAsync(tenantId, row =>
                    {
                        endedEpisode = row.EntraTenantNotFoundSince;
                        return region.ApplyTo(row);
                    }, BackupSource, "Entra tenant region").ConfigureAwait(false);
                    if (update.Status != TenantConfigUpdateStatus.Updated)
                        return;

                    tally.CountRegionWritten();
                    if (endedEpisode is { } since)
                    {
                        tally.CountFoundAgain(scanned);
                        _logger.LogWarning(
                            "Entra knows tenant {TenantId} again (not found since {Since:o}); mark cleared", tenantId, since);
                    }
                }
                else if (lookup.TenantNotFound)
                {
                    tally.CountNotFound();
                    // The scan already holds the mark: nothing new, no write and no log.
                    if (scanned.EntraTenantNotFoundSince != null)
                        return;

                    var now = _time.GetUtcNow().UtcDateTime;
                    var update = await _tenantConfigService.UpdateAsync(
                        tenantId, row => MarkNotFound(row, now), BackupSource, "Entra tenant not found").ConfigureAwait(false);
                    if (update.Status != TenantConfigUpdateStatus.Updated)
                        return;

                    tally.CountNewlyNotFound(scanned);
                    _logger.LogWarning(
                        "Entra does not know tenant {TenantId} ({Reason}); marked not found", tenantId, lookup.Failure);
                }
                else
                {
                    tally.CountFailed(tenantId, lookup.Failure ?? "no answer", null);
                    report?.Fail($"tenant {tenantId}: {lookup.Failure ?? "no answer"}");
                }
            }
            catch (Exception ex)
            {
                tally.CountFailed(tenantId, ex.GetType().Name, ex);
                report?.Fail($"tenant {tenantId}", ex);
            }
        }

        /// <summary>Sets the mark only on a row that has none: a repeated answer changes nothing.</summary>
        private static bool MarkNotFound(TenantConfiguration row, DateTime now)
        {
            if (row.EntraTenantNotFoundSince != null)
                return false;
            row.EntraTenantNotFoundSince = now;
            return true;
        }

        /// <summary>One line per run for the tenants without answer or with a failing write, not one per tenant.</summary>
        private void LogFailures(Tally tally)
        {
            if (tally.Failed == 0)
                return;
            _logger.LogWarning(
                tally.FirstException,
                "Entra tenant lookup: {Failed} of {Checked} tenant(s) without answer or not written; first {TenantId}: {Reason}",
                tally.Failed, tally.Checked, tally.FirstFailedTenant, tally.FirstFailure);
        }

        /// <summary>
        /// The counters of one run; the button's check updates them from several lookups at once. Found and
        /// NotFound count Entra's answers; Failed counts a lookup without answer and a write that threw.
        /// </summary>
        private sealed class Tally
        {
            private int _checked;
            private int _found;
            private int _notFound;
            private int _newlyNotFound;
            private int _foundAgain;
            private int _failed;
            private int _regionsWritten;
            private readonly ConcurrentQueue<EntraTenantRef> _newlyNotFoundTenants = new();
            private readonly ConcurrentQueue<EntraTenantRef> _foundAgainTenants = new();
            private string? _firstFailedTenant;
            private string? _firstFailure;
            private Exception? _firstException;

            public int Checked => Volatile.Read(ref _checked);
            public int Found => Volatile.Read(ref _found);
            public int NotFound => Volatile.Read(ref _notFound);
            public int NewlyNotFound => Volatile.Read(ref _newlyNotFound);
            public int FoundAgain => Volatile.Read(ref _foundAgain);
            public int Failed => Volatile.Read(ref _failed);
            public int RegionsWritten => Volatile.Read(ref _regionsWritten);
            public IReadOnlyList<EntraTenantRef> NewlyNotFoundTenants => _newlyNotFoundTenants.ToArray();
            public IReadOnlyList<EntraTenantRef> FoundAgainTenants => _foundAgainTenants.ToArray();
            public string? FirstFailedTenant => Volatile.Read(ref _firstFailedTenant);
            public string? FirstFailure => Volatile.Read(ref _firstFailure);
            public Exception? FirstException => Volatile.Read(ref _firstException);

            public void CountChecked() => Interlocked.Increment(ref _checked);
            public void CountFound() => Interlocked.Increment(ref _found);
            public void CountNotFound() => Interlocked.Increment(ref _notFound);
            public void CountNewlyNotFound(TenantConfiguration row)
            {
                Interlocked.Increment(ref _newlyNotFound);
                _newlyNotFoundTenants.Enqueue(new EntraTenantRef(row.TenantId, row.DomainName));
            }

            public void CountFoundAgain(TenantConfiguration row)
            {
                Interlocked.Increment(ref _foundAgain);
                _foundAgainTenants.Enqueue(new EntraTenantRef(row.TenantId, row.DomainName));
            }
            public void CountRegionWritten() => Interlocked.Increment(ref _regionsWritten);

            public void CountFailed(string tenantId, string reason, Exception? exception)
            {
                Interlocked.Increment(ref _failed);
                if (Interlocked.CompareExchange(ref _firstFailedTenant, tenantId, null) == null)
                {
                    Volatile.Write(ref _firstFailure, reason);
                    Volatile.Write(ref _firstException, exception);
                }
            }
        }
    }
}

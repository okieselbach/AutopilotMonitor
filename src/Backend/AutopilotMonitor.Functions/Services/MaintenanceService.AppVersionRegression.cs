using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services
{
    /// <summary>
    /// Partial: app-version duration regression radar (sibling of the F3 rule radar).
    /// </summary>
    public partial class MaintenanceService
    {
        /// <summary>App setting kill switch: set to "true" to skip the radar entirely. Fail-open — the radar only notifies, it never mutates data.</summary>
        internal const string AppVersionRadarKillSwitchSetting = "AppVersionRegressionRadarDisabled";

        /// <summary>
        /// Detects per-tenant apps whose newest version's median install duration regressed
        /// (≥2× and ≥5 min over the previous version — <see cref="AppVersionRegressionRadar"/>)
        /// and reconciles the alert episodes in the notification tracker:
        /// new finding → tracker row + tenant bell + AppVersionDurationRegression ops event,
        /// exactly once per (app, version) episode; still-regressed → numbers refreshed
        /// (FirstNotifiedAt untouched); no longer regressed → re-arm check (version drained,
        /// or median back under 1.5×) deletes the row so a future regression rings again.
        /// The tracker's 30d retention sweep re-arms long-burning episodes by design.
        /// <para>
        /// Reads the trailing <see cref="AppVersionRegressionRadar.HorizonDays"/> days of install
        /// summaries tenant by tenant (see <see cref="RunAppVersionRadarPassAsync"/>).
        /// Idempotent per pass via the tracker dedup. A failed tenant is logged and reported; the others still run.
        /// </para>
        /// </summary>
        internal async Task RunAppVersionRegressionRadarAsync(MaintenanceTaskReporter report)
        {
            if (string.Equals(_configuration[AppVersionRadarKillSwitchSetting], "true", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("App-version regression radar skipped ({Setting}=true)", AppVersionRadarKillSwitchSetting);
                report.Skip($"{AppVersionRadarKillSwitchSetting} is true");
                return;
            }

            var sw = Stopwatch.StartNew();
            var sinceUtc = DateTime.UtcNow.AddDays(-AppVersionRegressionRadar.HorizonDays);
            var tenantIds = await _maintenanceRepo.GetAllTenantIdsAsync();

            var pass = await RunAppVersionRadarPassAsync(
                tenantIds,
                tenantId => _metricsRepo.GetAppsDashboardSummariesAsync(sinceUtc, tenantId),
                EvaluateTenantAppVersionRegressionsAsync,
                (tenantId, tenantEx) =>
                {
                    _logger.LogWarning(tenantEx, "App-version regression radar failed for tenant {TenantId} (non-fatal)", tenantId);
                    report.Fail($"tenant {tenantId}", tenantEx);
                });

            sw.Stop();
            _logger.LogInformation(
                "App-version regression radar: {Tenants} tenants over {Rows} install summaries — {Fired} fired, {Refreshed} refreshed, {Rearmed} re-armed in {Ms}ms",
                pass.Tenants, pass.Rows, pass.Fired, pass.Refreshed, pass.Rearmed, sw.ElapsedMilliseconds);
            report.Count("fired", pass.Fired);
            report.Count("refreshed", pass.Refreshed);
            report.Count("re-armed", pass.Rearmed);
        }

        /// <summary>
        /// Loads and evaluates one tenant at a time, so a pass holds at most one tenant's rows and
        /// its memory follows the largest tenant, not the fleet.
        /// </summary>
        internal static async Task<(int Tenants, long Rows, int Fired, int Refreshed, int Rearmed)> RunAppVersionRadarPassAsync(
            IEnumerable<string> tenantIds,
            Func<string, Task<List<AppInstallSummary>>> loadTenant,
            Func<string, List<AppInstallSummary>, Task<(int Fired, int Refreshed, int Rearmed)>> evaluateTenant,
            Action<string, Exception> onTenantFailed)
        {
            int tenants = 0, fired = 0, refreshed = 0, rearmed = 0;
            long rows = 0;

            foreach (var tenantId in tenantIds)
            {
                try
                {
                    var summaries = await loadTenant(tenantId);

                    // Never evaluate an empty list: re-arm reads "no rows" as "version drained" and
                    // would delete the tenant's open episodes, and a failed read also returns empty.
                    if (summaries.Count == 0)
                        continue;

                    tenants++;
                    rows += summaries.Count;
                    var (f, r, a) = await evaluateTenant(tenantId, summaries);
                    fired += f;
                    refreshed += r;
                    rearmed += a;
                }
                catch (Exception tenantEx)
                {
                    onTenantFailed(tenantId, tenantEx);
                }
            }

            return (tenants, rows, fired, refreshed, rearmed);
        }

        private async Task<(int Fired, int Refreshed, int Rearmed)> EvaluateTenantAppVersionRegressionsAsync(
            string tenantId, System.Collections.Generic.List<AppInstallSummary> tenantSummaries)
        {
            var findings = AppVersionRegressionRadar.Evaluate(tenantSummaries);
            var active = await _hardwareRejectionTracker.GetAppVersionRegressionsAsync(tenantId);
            var activeByKey = active.ToDictionary(
                a => AppVersionEpisodeKey(a.Source, a.AppName, a.CurrentVersion), StringComparer.OrdinalIgnoreCase);

            int fired = 0, refreshed = 0, rearmed = 0;
            var firedKeys = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var finding in findings)
            {
                var key = AppVersionEpisodeKey(finding.Source, finding.AppName, finding.CurrentVersion);
                firedKeys.Add(key);

                if (activeByKey.TryGetValue(key, out var existing))
                {
                    // Episode still burning: refresh numbers for the versionRegressions[] block;
                    // FirstNotifiedAt never moves (retention re-arm counts from the bell).
                    await _hardwareRejectionTracker.RefreshAppVersionRegressionAsync(
                        tenantId, BuildAppVersionAlert(finding, existing.FirstNotifiedAt));
                    refreshed++;
                    continue;
                }

                var alert = BuildAppVersionAlert(finding, DateTime.UtcNow);
                if (!await _hardwareRejectionTracker.TryRegisterAppVersionRegressionAsync(tenantId, alert))
                    continue; // a concurrent pass won the episode — its bell suffices

                fired++;
                var isIme = finding.Source == AppInstallSources.Ime;
                await _tenantNotificationService.CreateNotificationAsync(
                    tenantId,
                    type: "app_version_duration_regression",
                    title: $"Install duration regressed: {finding.AppName}" + (isIme ? string.Empty : " (RealmJoin)"),
                    message: BuildAppVersionRegressionMessage(finding),
                    // Canonical appDetailUrl shape (lib/routes.ts) with the radar's horizon window;
                    // source is omitted for IME, its default.
                    href: $"/apps/detail?name={Uri.EscapeDataString(finding.AppName)}&days={AppVersionRegressionRadar.HorizonDays}"
                          + (isIme ? string.Empty : $"&source={Uri.EscapeDataString(finding.Source)}"));
                await _opsEventService.RecordAppVersionDurationRegressionAsync(
                    tenantId, finding.AppName, finding.Source, finding.CurrentVersion, finding.PreviousVersion,
                    finding.CurrentMedianSeconds, finding.PreviousMedianSeconds,
                    finding.CurrentMeasuredCount, finding.PreviousMeasuredCount, finding.Lift);
            }

            foreach (var alert in active)
            {
                if (firedKeys.Contains(AppVersionEpisodeKey(alert.Source, alert.AppName, alert.CurrentVersion)))
                    continue;

                if (AppVersionRegressionRadar.ShouldReArm(tenantSummaries, alert))
                {
                    await _hardwareRejectionTracker.DeleteAppVersionRegressionAsync(tenantId, alert.Source, alert.AppName, alert.CurrentVersion);
                    rearmed++;
                }
                else
                {
                    // Elevated but below the fire gates (between 1.5× and 2×, or the absolute
                    // delta shrank): keep the episode, refresh the numbers so the
                    // versionRegressions[] block stays honest.
                    var refreshedAlert = TryBuildOngoingAppVersionAlert(tenantSummaries, alert);
                    if (refreshedAlert != null)
                    {
                        await _hardwareRejectionTracker.RefreshAppVersionRegressionAsync(tenantId, refreshedAlert);
                        refreshed++;
                    }
                }
            }

            return (fired, refreshed, rearmed);
        }

        private static string AppVersionEpisodeKey(string source, string appName, string version)
            => $"{AppInstallSources.Normalize(source)}\n{appName}\n{version}";

        private static AppVersionRegressionAlert BuildAppVersionAlert(
            AppVersionDurationRegressionFinding finding, DateTime firstNotifiedAt)
            => new()
            {
                TenantId = finding.TenantId,
                AppName = finding.AppName,
                Source = finding.Source,
                CurrentVersion = finding.CurrentVersion,
                PreviousVersion = finding.PreviousVersion,
                CurrentMedianSeconds = finding.CurrentMedianSeconds,
                PreviousMedianSeconds = finding.PreviousMedianSeconds,
                CurrentMeasuredCount = finding.CurrentMeasuredCount,
                PreviousMeasuredCount = finding.PreviousMeasuredCount,
                Lift = finding.Lift,
                FirstNotifiedAt = firstNotifiedAt,
                LastEvaluatedAt = DateTime.UtcNow,
            };

        /// <summary>
        /// Refresh payload for a still-open episode below the fire gates: recomputed medians
        /// against the SAME version pair, everything identifying carried over. Null when either
        /// version has left the horizon — the stale numbers then remain until re-arm/retention.
        /// </summary>
        private static AppVersionRegressionAlert? TryBuildOngoingAppVersionAlert(
            System.Collections.Generic.IReadOnlyList<AppInstallSummary> tenantSummaries, AppVersionRegressionAlert existing)
        {
            var source = AppInstallSources.Normalize(existing.Source);
            var stats = AppVersionRegressionRadar.ComputeVersionStatsForApp(tenantSummaries, source, existing.AppName);
            var current = stats.FirstOrDefault(s => string.Equals(s.Version, existing.CurrentVersion, StringComparison.Ordinal));
            var previous = stats.FirstOrDefault(s => string.Equals(s.Version, existing.PreviousVersion, StringComparison.Ordinal));
            if (current == null || previous == null || previous.MedianSeconds <= 0)
                return null;

            return new AppVersionRegressionAlert
            {
                TenantId = existing.TenantId,
                AppName = existing.AppName,
                Source = source,
                CurrentVersion = existing.CurrentVersion,
                PreviousVersion = existing.PreviousVersion,
                CurrentMedianSeconds = current.MedianSeconds,
                PreviousMedianSeconds = previous.MedianSeconds,
                CurrentMeasuredCount = current.MeasuredCount,
                PreviousMeasuredCount = previous.MeasuredCount,
                Lift = Math.Round((double)current.MedianSeconds / previous.MedianSeconds, 1),
                FirstNotifiedAt = existing.FirstNotifiedAt,
                LastEvaluatedAt = DateTime.UtcNow,
            };
        }

        /// <summary>
        /// Bell message with the full numbers (the admin can verify without a portal round-trip). Minutes, one decimal.
        /// Invariant culture: the message is English text, never "2,6x" on a host with a decimal comma.
        /// </summary>
        internal static string BuildAppVersionRegressionMessage(AppVersionDurationRegressionFinding finding)
        {
            var fromMin = Math.Round(finding.PreviousMedianSeconds / 60.0, 1);
            var toMin = Math.Round(finding.CurrentMedianSeconds / 60.0, 1);
            return string.Create(CultureInfo.InvariantCulture,
                $"Median install duration rose from {fromMin} to {toMin} min after version {finding.CurrentVersion} " +
                $"({finding.CurrentMeasuredCount} measured installs vs {finding.PreviousMeasuredCount} on version {finding.PreviousVersion}) " +
                $"— lift {finding.Lift}x over the last {AppVersionRegressionRadar.HorizonDays} days.");
        }
    }
}

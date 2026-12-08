using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Services.EmailUpdates;

/// <summary>
/// The e-mail updates sweep of the 2-hourly maintenance run (task <c>emailUpdates</c>). It deletes
/// requests nobody confirmed while their link worked (the confirmation mail and the confirm page say
/// "the request is deleted after 48 hours"), the counter rests of ended subscriptions once their
/// window closed, and lookup rows that no subscription names. A subscription of a tenant that
/// offboards goes with the offboarding wipe; the sweep never decides by tenant, because the
/// home tenant of a Global Admin or Global Reader need not be onboarded at all.
/// </summary>
public class EmailUpdatesMaintenance
{
    /// <summary>A lookup row younger than this may belong to a subscription that is being written right now.</summary>
    internal static readonly TimeSpan OrphanGrace = TimeSpan.FromHours(1);

    private readonly IEmailUpdateSubscriptionRepository _repo;
    private readonly ILogger<EmailUpdatesMaintenance> _logger;
    private readonly TimeProvider _clock;

    public EmailUpdatesMaintenance(IEmailUpdateSubscriptionRepository repo, ILogger<EmailUpdatesMaintenance> logger, TimeProvider? clock = null)
    {
        _repo = repo;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task RunAsync(MaintenanceTaskReporter report)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var named = new HashSet<(EmailUpdateLookupKind, string)>();
        int lapsedRequests = 0, closedRests = 0, orphanLookups = 0;

        try
        {
            foreach (var row in await _repo.GetAllAsync().ConfigureAwait(false))
            {
                var lapsed = row.Status == Constants.EmailUpdates.Status.Pending && !(row.ConfirmExpiresUtc > now);
                var closedRest = row.Status != Constants.EmailUpdates.Status.Pending
                                 && row.Status != Constants.EmailUpdates.Status.Confirmed
                                 && EmailUpdateRules.Window(row, now).Count == 0;
                if ((lapsed || closedRest) && await _repo.TryDeleteAsync(row).ConfigureAwait(false))
                {
                    if (lapsed) lapsedRequests++;
                    else closedRests++;
                    continue;
                }

                // Kept (or changed underneath, then it names at least these): its lookup rows stay.
                if (row.ConfirmCodeHash != null)
                    named.Add((EmailUpdateLookupKind.Confirm, row.ConfirmCodeHash));
                if (row.UnsubscribeToken != null)
                    named.Add((EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(row.UnsubscribeToken)));
            }
        }
        catch (Exception ex)
        {
            // Without the complete list of subscriptions no lookup row is provably an orphan.
            _logger.LogWarning(ex, "E-mail updates maintenance: subscription sweep failed");
            report.Fail("subscriptions", ex);
            Report(report, lapsedRequests, closedRests, orphanLookups);
            return;
        }

        try
        {
            foreach (var lookup in await _repo.GetAllLookupsAsync().ConfigureAwait(false))
            {
                if (named.Contains((lookup.Kind, lookup.SecretHash)) || lookup.CreatedUtc > now - OrphanGrace)
                    continue;
                await _repo.DeleteLookupAsync(lookup.Kind, lookup.SecretHash).ConfigureAwait(false);
                orphanLookups++;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "E-mail updates maintenance: lookup sweep failed");
            report.Fail("lookup rows", ex);
        }

        Report(report, lapsedRequests, closedRests, orphanLookups);
    }

    private static void Report(MaintenanceTaskReporter report, int lapsedRequests, int closedRests, int orphanLookups)
    {
        report.Count("lapsedRequests", lapsedRequests);
        report.Count("closedRests", closedRests);
        report.Count("orphanLookups", orphanLookups);
    }
}

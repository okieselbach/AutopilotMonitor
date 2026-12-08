using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using static AutopilotMonitor.Functions.Tests.EmailUpdates.EmailUpdatesHarness;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// The <c>emailUpdates</c> maintenance task: an unconfirmed request goes once its link stopped working
/// (the mails promise "deleted after 48 hours"), a counter rest once its window closed, a lookup row once
/// no subscription names it and it is old enough not to belong to one being written. A live subscription
/// and its lookups always stay, and the sweep never decides by tenant.
/// </summary>
public class EmailUpdatesMaintenanceTests
{
    [Fact]
    public async Task A_request_nobody_confirmed_goes_with_its_lookups_after_48_hours()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        h.Clock.Advance(TimeSpan.FromHours(47));
        var report = new MaintenanceTaskReporter();

        await h.Maintenance.RunAsync(report);
        Assert.NotNull(h.Repo.Row(HomeTenant, AnnaOid));
        Assert.Equal(2, h.Repo.Lookups.Count);

        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.Maintenance.RunAsync(report);

        Assert.Null(h.Repo.Row(HomeTenant, AnnaOid));
        Assert.Empty(h.Repo.Lookups);
        Assert.Equal(0, report.FailureCount);
    }

    [Fact]
    public async Task A_confirmed_subscription_and_its_token_stay_however_old()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();
        h.Clock.Advance(TimeSpan.FromDays(400));

        await h.Maintenance.RunAsync(new MaintenanceTaskReporter());

        Assert.Equal(Constants.EmailUpdates.Status.Confirmed, h.Repo.Row(HomeTenant, AnnaOid)!.Status);
        Assert.NotNull(h.Repo.Lookup(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(token)));
        Assert.True((await h.Sut.UnsubscribeAsync(token)).Ok);
    }

    [Fact]
    public async Task A_counter_rest_stays_while_its_window_is_open_and_goes_after()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        await h.Sut.EndAsync(Anna);
        h.Clock.Advance(TimeSpan.FromHours(23));

        await h.Maintenance.RunAsync(new MaintenanceTaskReporter());
        Assert.Equal(Constants.EmailUpdates.Status.None, h.Repo.Row(HomeTenant, AnnaOid)!.Status);

        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.Maintenance.RunAsync(new MaintenanceTaskReporter());
        Assert.Null(h.Repo.Row(HomeTenant, AnnaOid));
    }

    [Fact]
    public async Task An_orphan_lookup_goes_only_after_the_grace_period()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();
        // A lookup no row names: a crashed request, or one whose row write is still on its way.
        var orphan = new EmailUpdateLookup
        {
            Kind = EmailUpdateLookupKind.Confirm,
            SecretHash = SecretHash.Of(new string('B', 22)),
            TenantId = HomeTenant,
            ObjectId = AnnaOid,
            CreatedUtc = h.Now,
        };
        h.Repo.SeedLookup(orphan);

        await h.Maintenance.RunAsync(new MaintenanceTaskReporter());
        Assert.NotNull(h.Repo.Lookup(orphan.Kind, orphan.SecretHash));

        h.Clock.Advance(EmailUpdatesMaintenance.OrphanGrace + TimeSpan.FromSeconds(1));
        await h.Maintenance.RunAsync(new MaintenanceTaskReporter());

        Assert.Null(h.Repo.Lookup(orphan.Kind, orphan.SecretHash));
        Assert.NotNull(h.Repo.Lookup(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(token)));
    }

    [Fact]
    public async Task A_request_renewed_while_the_sweep_runs_keeps_its_token_lookup()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        var token = h.Repo.Row(HomeTenant, AnnaOid)!.UnsubscribeToken!;
        h.Clock.Advance(TimeSpan.FromHours(49));
        // The person asks again between the sweep's read and its delete: the delete loses.
        h.Repo.BeforeWrite = repo =>
        {
            var row = repo.Row(HomeTenant, AnnaOid)!;
            row.ConfirmExpiresUtc = h.Now.AddHours(48);
            repo.Seed(row);
        };

        await h.Maintenance.RunAsync(new MaintenanceTaskReporter());

        Assert.NotNull(h.Repo.Row(HomeTenant, AnnaOid));
        Assert.NotNull(h.Repo.Lookup(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(token)));
    }

    [Fact]
    public async Task A_failed_lookup_scan_fails_the_task_and_leaves_the_lookups_for_the_next_run()
    {
        var h = new EmailUpdatesHarness();
        await h.SubscribeAsync();
        h.Clock.Advance(TimeSpan.FromHours(49));
        h.Repo.FailLookupScan = true;
        var report = new MaintenanceTaskReporter();

        await h.Maintenance.RunAsync(report);

        Assert.Equal(1, report.FailureCount);
        Assert.Null(h.Repo.Row(HomeTenant, AnnaOid));
        Assert.Equal(2, h.Repo.Lookups.Count);
        Assert.StartsWith("lapsedRequests 1, closedRests 0, orphanLookups 0; 1 failed: lookup rows", report.Summary);
    }

    [Fact]
    public async Task Without_the_complete_row_list_no_lookup_counts_as_an_orphan()
    {
        var h = new EmailUpdatesHarness();
        var token = await h.SubscribeConfirmedAsync();
        h.Clock.Advance(TimeSpan.FromDays(3));
        h.Repo.FailRowScan = true;
        var report = new MaintenanceTaskReporter();

        await h.Maintenance.RunAsync(report);

        Assert.Equal(1, report.FailureCount);
        Assert.NotNull(h.Repo.Lookup(EmailUpdateLookupKind.Unsubscribe, SecretHash.Of(token)));
        Assert.StartsWith("lapsedRequests 0, closedRests 0, orphanLookups 0; 1 failed: subscriptions", report.Summary);
    }
}

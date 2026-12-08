using AutopilotMonitor.Functions.Services.EmailUpdates;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// Wire pins for the e-mail updates responses (plan email-updates-subscription): each fact sets the
/// shape the portal pages read (key names, order, and which keys vanish when empty) as an anonymous
/// literal against the typed DTO, via <see cref="ApiResponseWireParityTests.AssertWireIdentical"/>.
/// The status cases come from the service's own projection, so a field it starts or stops filling
/// shows up here.
/// </summary>
public class EmailUpdatesWireParityTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    private static EmailUpdateSubscription Row(string status) => new()
    {
        TenantId = EmailUpdatesHarness.HomeTenant,
        ObjectId = EmailUpdatesHarness.AnnaOid,
        Status = status,
        Email = "anna@contoso.invalid",
        WhatsNew = true,
        Announcements = false,
        ConfirmCodeHash = status == Constants.EmailUpdates.Status.Pending ? "hash" : null,
        ConfirmExpiresUtc = status == Constants.EmailUpdates.Status.Pending ? Now.AddHours(40) : null,
        ConfirmedUtc = Now.AddDays(-2),
        UnsubscribeToken = "token",
    };

    [Fact]
    public void Status_none_carries_neither_address_nor_date()
    {
        ApiResponseWireParityTests.AssertWireIdentical(
            new { status = "none", whatsNew = false, announcements = false },
            EmailUpdatesService.ToStatus(null, Now));
    }

    [Fact]
    public void Status_pending_carries_the_address_but_no_date()
    {
        ApiResponseWireParityTests.AssertWireIdentical(
            new { status = "pending", email = "anna@contoso.invalid", whatsNew = true, announcements = false },
            EmailUpdatesService.ToStatus(Row(Constants.EmailUpdates.Status.Pending), Now));
    }

    [Fact]
    public void Status_confirmed_carries_address_and_date()
    {
        ApiResponseWireParityTests.AssertWireIdentical(
            new { status = "confirmed", email = "anna@contoso.invalid", whatsNew = true, announcements = false, confirmedUtc = Now.AddDays(-2) },
            EmailUpdatesService.ToStatus(Row(Constants.EmailUpdates.Status.Confirmed), Now));
    }

    [Fact]
    public void Confirm_answers_address_and_topics()
    {
        ApiResponseWireParityTests.AssertWireIdentical(
            new { email = "anna@contoso.invalid", whatsNew = false, announcements = true },
            new EmailUpdatesConfirmResponse { Email = "anna@contoso.invalid", WhatsNew = false, Announcements = true });
    }

    [Fact]
    public void Unsubscribe_answers_the_address()
    {
        ApiResponseWireParityTests.AssertWireIdentical(
            new { email = "anna@contoso.invalid" },
            new EmailUpdatesUnsubscribeResponse { Email = "anna@contoso.invalid" });
    }
}

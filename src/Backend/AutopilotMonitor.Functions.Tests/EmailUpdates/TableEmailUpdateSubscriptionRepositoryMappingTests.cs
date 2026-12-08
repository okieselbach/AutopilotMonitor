using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure;
using Azure.Data.Tables;
using static AutopilotMonitor.Functions.Tests.TableMappingAssert;

namespace AutopilotMonitor.Functions.Tests.EmailUpdates;

/// <summary>
/// Store → Map round trip of <see cref="TableEmailUpdateSubscriptionRepository"/>. A subscription row
/// decides who gets mail, and a lookup row is what a link in a mail resolves to: a column dropped on
/// either side is a confirmation that never lands, a topic that flips, or a token that stops working.
/// </summary>
public class TableEmailUpdateSubscriptionRepositoryMappingTests
{
    private static readonly DateTime Anchor = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    private static readonly Dictionary<string, string> SubscriptionKeys = new() { ["TenantId"] = "PartitionKey", ["ObjectId"] = "RowKey" };
    private static readonly Dictionary<string, string> LookupKeys = new() { ["Kind"] = "PartitionKey", ["SecretHash"] = "RowKey", ["ObjectId"] = "Oid" };

    private static EmailUpdateSubscription FullSubscription() => new()
    {
        TenantId = "11111111-1111-1111-1111-111111111111",
        ObjectId = "aaaaaaaa-0000-0000-0000-000000000001",
        Status = Constants.EmailUpdates.Status.Pending,
        Email = "anna@contoso.invalid",
        WhatsNew = true,
        Announcements = true,
        ConfirmCodeHash = "code-hash",
        ConfirmExpiresUtc = Anchor.AddHours(48),
        ConfirmMailsInWindow = 2,
        ConfirmWindowStartUtc = Anchor.AddHours(-3),
        RequestedUtc = Anchor,
        ConfirmedUtc = Anchor.AddDays(-30),
        UnsubscribeToken = "unsubscribe-token",
        ETag = "W/\"datetime'2026-12-07T10%3A00%3A00Z'\"",
    };

    private static EmailUpdateLookup FullLookup() => new()
    {
        Kind = EmailUpdateLookupKind.Unsubscribe,
        SecretHash = "secret-hash",
        TenantId = "11111111-1111-1111-1111-111111111111",
        ObjectId = "aaaaaaaa-0000-0000-0000-000000000001",
        CreatedUtc = Anchor,
    };

    private static EmailUpdateSubscription RoundTrip(EmailUpdateSubscription s)
    {
        var entity = TableEmailUpdateSubscriptionRepository.StoreSubscription(s);
        entity.ETag = new ETag(s.ETag ?? string.Empty);
        return TableEmailUpdateSubscriptionRepository.MapSubscription(entity);
    }

    // ── Subscriptions ───────────────────────────────────────────────────────

    [Fact]
    public void Subscription_round_trip_preserves_every_property()
    {
        var subscription = FullSubscription();

        AssertSameProperties(subscription, RoundTrip(subscription));
    }

    [Fact]
    public void Subscription_fixture_sets_every_property_to_a_distinct_non_default_value()
        => AssertFixtureIsDistinctAndNonDefault(FullSubscription(), "WhatsNew", "Announcements");

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Each_topic_keeps_its_own_column(bool whatsNew, bool announcements)
    {
        var subscription = FullSubscription();
        subscription.WhatsNew = whatsNew;
        subscription.Announcements = announcements;

        var mapped = RoundTrip(subscription);

        Assert.Equal(whatsNew, mapped.WhatsNew);
        Assert.Equal(announcements, mapped.Announcements);
    }

    [Fact]
    public void Subscription_store_writes_every_property_as_a_column_or_key()
    {
        var entity = TableEmailUpdateSubscriptionRepository.StoreSubscription(FullSubscription());

        AssertEveryPropertyIsStored<EmailUpdateSubscription>(entity, SubscriptionKeys, "ETag");
    }

    [Fact]
    public void Subscription_keys_are_lower_case()
    {
        var subscription = FullSubscription();
        subscription.TenantId = subscription.TenantId.ToUpperInvariant();
        subscription.ObjectId = subscription.ObjectId.ToUpperInvariant();

        var entity = TableEmailUpdateSubscriptionRepository.StoreSubscription(subscription);

        Assert.Equal("11111111-1111-1111-1111-111111111111", entity.PartitionKey);
        Assert.Equal("aaaaaaaa-0000-0000-0000-000000000001", entity.RowKey);
    }

    [Fact]
    public void Subscription_store_labels_every_date_utc_without_moving_it()
    {
        var input = WithUnspecifiedKinds(FullSubscription());

        var entity = TableEmailUpdateSubscriptionRepository.StoreSubscription(input);
        var mapped = TableEmailUpdateSubscriptionRepository.MapSubscription(entity);

        AssertDatesStoredAsUtc(input, entity, mapped);
    }

    [Fact]
    public void A_cleared_subscription_round_trips_its_nulls()
    {
        // What ending leaves behind: the counter rest (status none, no address, no code, no token).
        var rest = new EmailUpdateSubscription
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            ObjectId = "aaaaaaaa-0000-0000-0000-000000000001",
            Status = Constants.EmailUpdates.Status.None,
            ConfirmMailsInWindow = 3,
            ConfirmWindowStartUtc = Anchor,
            ETag = "W/\"1\"",
        };

        AssertSameProperties(rest, RoundTrip(rest));
    }

    [Fact]
    public void A_row_without_columns_maps_to_status_none_without_secrets()
    {
        var mapped = TableEmailUpdateSubscriptionRepository.MapSubscription(new TableEntity("t", "o"));

        Assert.Equal(Constants.EmailUpdates.Status.None, mapped.Status);
        Assert.Equal(string.Empty, mapped.Email);
        Assert.Null(mapped.ConfirmCodeHash);
        Assert.Null(mapped.UnsubscribeToken);
        Assert.Equal(0, mapped.ConfirmMailsInWindow);
    }

    [Fact]
    public void Empty_secret_columns_map_to_null()
    {
        var entity = TableEmailUpdateSubscriptionRepository.StoreSubscription(FullSubscription());
        entity["ConfirmCodeHash"] = string.Empty;
        entity["UnsubscribeToken"] = string.Empty;

        var mapped = TableEmailUpdateSubscriptionRepository.MapSubscription(entity);

        Assert.Null(mapped.ConfirmCodeHash);
        Assert.Null(mapped.UnsubscribeToken);
    }

    // ── Lookups ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(EmailUpdateLookupKind.Confirm, TableEmailUpdateSubscriptionRepository.ConfirmPartition)]
    [InlineData(EmailUpdateLookupKind.Unsubscribe, TableEmailUpdateSubscriptionRepository.UnsubscribePartition)]
    public void Lookup_round_trip_preserves_every_property_in_its_partition(EmailUpdateLookupKind kind, string partition)
    {
        var lookup = FullLookup();
        lookup.Kind = kind;

        var entity = TableEmailUpdateSubscriptionRepository.StoreLookup(lookup);

        Assert.Equal(partition, entity.PartitionKey);
        Assert.Equal(lookup.SecretHash, entity.RowKey);
        AssertSameProperties(lookup, TableEmailUpdateSubscriptionRepository.MapLookup(entity));
    }

    [Fact]
    public void Lookup_fixture_sets_every_property_to_a_distinct_non_default_value()
        => AssertFixtureIsDistinctAndNonDefault(FullLookup());

    [Fact]
    public void Lookup_store_writes_every_property_as_a_column_or_key()
    {
        var entity = TableEmailUpdateSubscriptionRepository.StoreLookup(FullLookup());

        AssertEveryPropertyIsStored<EmailUpdateLookup>(entity, LookupKeys);
    }

    [Fact]
    public void Lookup_store_labels_the_date_utc_without_moving_it()
    {
        var input = WithUnspecifiedKinds(FullLookup());

        var entity = TableEmailUpdateSubscriptionRepository.StoreLookup(input);

        AssertDatesStoredAsUtc(input, entity, TableEmailUpdateSubscriptionRepository.MapLookup(entity));
    }

    [Fact]
    public void A_row_outside_the_lookup_partitions_is_never_read_as_a_lookup()
    {
        var subscriptionRow = TableEmailUpdateSubscriptionRepository.StoreSubscription(FullSubscription());

        Assert.Throws<InvalidOperationException>(() => TableEmailUpdateSubscriptionRepository.MapLookup(subscriptionRow));
    }
}

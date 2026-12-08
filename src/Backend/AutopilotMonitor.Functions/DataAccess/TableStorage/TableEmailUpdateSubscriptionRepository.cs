using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure;
using Azure.Data.Tables;

namespace AutopilotMonitor.Functions.DataAccess.TableStorage;

/// <summary>
/// Table-storage implementation of <see cref="IEmailUpdateSubscriptionRepository"/>. Like the push
/// repository it propagates storage exceptions: a swallowed write would leave a confirmation that
/// never lands or an unsubscribe that never happened. Writes replace whole rows, so a field the
/// service clears (code, token, address) is gone from storage, not merely null in the model.
/// </summary>
public class TableEmailUpdateSubscriptionRepository : IEmailUpdateSubscriptionRepository
{
    /// <summary>Partition of the confirmation-code lookup rows; the offboarding discriminator wipe names it.</summary>
    public const string ConfirmPartition = "confirm";

    /// <summary>Partition of the unsubscribe-token lookup rows; the offboarding discriminator wipe names it.</summary>
    public const string UnsubscribePartition = "unsub";

    private readonly TableClient _table;

    public TableEmailUpdateSubscriptionRepository(TableStorageService storage)
    {
        _table = storage.GetTableClient(Constants.TableNames.EmailUpdateSubscriptions);
    }

    // ── Subscriptions ───────────────────────────────────────────────────────

    public async Task<EmailUpdateSubscription?> GetAsync(string tenantId, string objectId)
    {
        try
        {
            var entity = await _table.GetEntityAsync<TableEntity>(tenantId.ToLowerInvariant(), objectId.ToLowerInvariant()).ConfigureAwait(false);
            return MapSubscription(entity.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> TryAddAsync(EmailUpdateSubscription subscription)
    {
        try
        {
            await _table.AddEntityAsync(StoreSubscription(subscription)).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            return false;
        }
    }

    public async Task<bool> TryReplaceAsync(EmailUpdateSubscription subscription)
    {
        try
        {
            await _table.UpdateEntityAsync(StoreSubscription(subscription), ReadETag(subscription), TableUpdateMode.Replace).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 412 || ex.Status == 404)
        {
            return false;
        }
    }

    public async Task<bool> TryDeleteAsync(EmailUpdateSubscription subscription)
    {
        try
        {
            await _table.DeleteEntityAsync(subscription.TenantId.ToLowerInvariant(), subscription.ObjectId.ToLowerInvariant(),
                ReadETag(subscription)).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 412 || ex.Status == 404)
        {
            return false;
        }
    }

    // ── Lookup rows ─────────────────────────────────────────────────────────

    public async Task<EmailUpdateLookup?> GetLookupAsync(EmailUpdateLookupKind kind, string secretHash)
    {
        try
        {
            var entity = await _table.GetEntityAsync<TableEntity>(PartitionOf(kind), secretHash).ConfigureAwait(false);
            return MapLookup(entity.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public Task PutLookupAsync(EmailUpdateLookup lookup)
        => _table.UpsertEntityAsync(StoreLookup(lookup), TableUpdateMode.Replace);

    public async Task DeleteLookupAsync(EmailUpdateLookupKind kind, string secretHash)
    {
        try
        {
            await _table.DeleteEntityAsync(PartitionOf(kind), secretHash).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }
    }

    // ── Maintenance ─────────────────────────────────────────────────────────

    public async Task<List<EmailUpdateSubscription>> GetAllAsync()
    {
        var result = new List<EmailUpdateSubscription>();
        var filter = TableClient.CreateQueryFilter($"PartitionKey ne {ConfirmPartition} and PartitionKey ne {UnsubscribePartition}");
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter).ConfigureAwait(false))
            result.Add(MapSubscription(entity));
        return result;
    }

    public async Task<List<EmailUpdateLookup>> GetAllLookupsAsync()
    {
        var result = new List<EmailUpdateLookup>();
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {ConfirmPartition} or PartitionKey eq {UnsubscribePartition}");
        await foreach (var entity in _table.QueryAsync<TableEntity>(filter).ConfigureAwait(false))
            result.Add(MapLookup(entity));
        return result;
    }

    // ── Mapping ─────────────────────────────────────────────────────────────

    internal static string PartitionOf(EmailUpdateLookupKind kind) => kind switch
    {
        EmailUpdateLookupKind.Confirm => ConfirmPartition,
        EmailUpdateLookupKind.Unsubscribe => UnsubscribePartition,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    internal static TableEntity StoreSubscription(EmailUpdateSubscription s) =>
        new(s.TenantId.ToLowerInvariant(), s.ObjectId.ToLowerInvariant())
        {
            ["Status"] = s.Status,
            ["Email"] = s.Email,
            ["WhatsNew"] = s.WhatsNew,
            ["Announcements"] = s.Announcements,
            ["ConfirmCodeHash"] = s.ConfirmCodeHash,
            ["ConfirmExpiresUtc"] = Utc(s.ConfirmExpiresUtc),
            ["ConfirmMailsInWindow"] = s.ConfirmMailsInWindow,
            ["ConfirmWindowStartUtc"] = Utc(s.ConfirmWindowStartUtc),
            ["RequestedUtc"] = Utc(s.RequestedUtc),
            ["ConfirmedUtc"] = Utc(s.ConfirmedUtc),
            ["UnsubscribeToken"] = s.UnsubscribeToken,
        };

    internal static EmailUpdateSubscription MapSubscription(TableEntity e) => new()
    {
        TenantId = e.PartitionKey,
        ObjectId = e.RowKey,
        Status = e.GetString("Status") ?? Constants.EmailUpdates.Status.None,
        Email = e.GetString("Email") ?? string.Empty,
        WhatsNew = e.GetBoolean("WhatsNew") ?? false,
        Announcements = e.GetBoolean("Announcements") ?? false,
        ConfirmCodeHash = NullIfEmpty(e.GetString("ConfirmCodeHash")),
        ConfirmExpiresUtc = e.GetDateTime("ConfirmExpiresUtc"),
        ConfirmMailsInWindow = e.GetInt32("ConfirmMailsInWindow") ?? 0,
        ConfirmWindowStartUtc = e.GetDateTime("ConfirmWindowStartUtc"),
        RequestedUtc = e.GetDateTime("RequestedUtc"),
        ConfirmedUtc = e.GetDateTime("ConfirmedUtc"),
        UnsubscribeToken = NullIfEmpty(e.GetString("UnsubscribeToken")),
        ETag = e.ETag.ToString(),
    };

    internal static TableEntity StoreLookup(EmailUpdateLookup l) =>
        new(PartitionOf(l.Kind), l.SecretHash)
        {
            ["TenantId"] = l.TenantId.ToLowerInvariant(),
            ["Oid"] = l.ObjectId.ToLowerInvariant(),
            ["CreatedUtc"] = DateTime.SpecifyKind(l.CreatedUtc, DateTimeKind.Utc),
        };

    internal static EmailUpdateLookup MapLookup(TableEntity e) => new()
    {
        Kind = e.PartitionKey switch
        {
            ConfirmPartition => EmailUpdateLookupKind.Confirm,
            UnsubscribePartition => EmailUpdateLookupKind.Unsubscribe,
            _ => throw new InvalidOperationException($"Partition '{e.PartitionKey}' holds no lookup rows."),
        },
        SecretHash = e.RowKey,
        TenantId = e.GetString("TenantId") ?? string.Empty,
        ObjectId = e.GetString("Oid") ?? string.Empty,
        CreatedUtc = e.GetDateTime("CreatedUtc") ?? DateTime.MinValue,
    };

    private static ETag ReadETag(EmailUpdateSubscription subscription)
        => string.IsNullOrEmpty(subscription.ETag)
            ? throw new ArgumentException("A conditional write needs the ETag the row was read with.", nameof(subscription))
            : new ETag(subscription.ETag);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    // Edm.DateTime cannot hold default(DateTime); nullable columns stay absent (null) instead.
    private static DateTime? Utc(DateTime? value)
        => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : null;
}

using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Tests.SessionCopy;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The tables whose session rows share their partition with other sessions (EventTypeIndex, CveIndex,
/// AppInstallSummaries), against real Table Storage semantics: the filter the storage applies finds exactly the rows a
/// read without a filter finds, in the indexes including those under a former start of the session, and none of
/// another session or tenant. Everything is written through the production writers.
/// </summary>
[Trait("Category", Azurite.Category)]
public class SessionDeletionIndexStorageTests
{
    private const string Tenant = SessionStorageSeed.Tenant;
    private const string Session = SessionStorageSeed.Session;
    private const string OtherSession = "dddddddd-0000-4000-8000-000000000004";
    private const string OtherTenant = "bbbbbbbb-0000-4000-8000-000000000002";
    private const string Script = "script_completed";

    private static readonly string[] Indexes = { Constants.TableNames.EventTypeIndex, Constants.TableNames.CveIndex };

    private static async Task IndexAsync(TableStorageService storage, string tenantId, string sessionId, DateTime at)
    {
        await storage.UpsertEventTypeIndexBatchAsync(tenantId, sessionId, new[]
        {
            new EnrollmentEvent { TenantId = tenantId, SessionId = sessionId, EventType = Script, Timestamp = at, Sequence = 1 },
            new EnrollmentEvent { TenantId = tenantId, SessionId = sessionId, EventType = "agent_started", Timestamp = at, Sequence = 2 },
        });
        await storage.ReplaceCveIndexEntriesAsync(tenantId, sessionId, Findings("CVE-2026-0001", "CVE-2026-0002"), previousFindings: null);
    }

    private static List<Dictionary<string, object>> Findings(params string[] cveIds) => new()
    {
        new Dictionary<string, object>
        {
            ["softwareName"] = "Contoso Widget",
            ["vulnerabilities"] = cveIds.Select(id => new Dictionary<string, object> { ["cveId"] = id, ["cvssScore"] = 7.5 }).ToList(),
        },
    };

    /// <summary>The session's rows of both indexes, found without a filter: every row read, told apart by its key alone.</summary>
    private static async Task<List<string>> RowsByKeyAsync(AzuriteTables tables, string tenantId, string sessionId)
    {
        var rows = new List<string>();
        foreach (var table in Indexes)
        {
            await foreach (var row in tables[table].QueryAsync<TableEntity>())
            {
                if (row.PartitionKey.StartsWith(tenantId + "_", StringComparison.Ordinal)
                    && (row.RowKey == sessionId || row.RowKey.EndsWith("_" + sessionId, StringComparison.Ordinal)))
                    rows.Add($"{table}|{row.PartitionKey}|{row.RowKey}");
            }
        }
        return rows.OrderBy(r => r, StringComparer.Ordinal).ToList();
    }

    private static Task<DeletionManifest> BuildManifestAsync(TableStorageService storage)
        => new DeletionManifestBuilder(storage).BuildAsync(
            Tenant, Session, "retention_cutoff", new DeletionActor { Type = "maintenance", Actor = "System.Maintenance" }, new DeletionRetentionContext());

    /// <summary>
    /// The check after the deletion sees a row that is still there, and is clean once the session's own rows are gone
    /// although the others' stand.
    /// </summary>
    private static async Task AssertVerifierSeesOnlyTheSessionAsync(AzuriteTables tables, TableStorageService storage, List<DeletionStep> steps)
    {
        var verifier = new CascadeVerificationService(storage, NullLogger<CascadeVerificationService>.Instance);
        var toVerify = new DeletionManifest { TenantId = Tenant, SessionId = Session, Steps = steps };
        var lastRow = steps[0].Rows[^1];
        foreach (var step in steps)
            foreach (var row in step.Rows.Where(r => r != lastRow))
                await tables[step.Table!].DeleteEntityAsync(row.Pk, row.Rk);
        var residual = Assert.Single((await verifier.VerifyAsync(toVerify)).Residuals);
        Assert.Equal((lastRow.Pk, lastRow.Rk), (residual.Pk, residual.Rk));

        await tables[steps[0].Table!].DeleteEntityAsync(lastRow.Pk, lastRow.Rk);
        Assert.True((await verifier.VerifyAsync(toVerify)).IsClean);
    }

    [Theory, AzuriteStore]
    public async Task A_deletion_finds_every_index_row_of_its_session_and_no_other(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(SessionStorageSeed.Tables);
        var storage = SessionStorageSeed.Storage(tables);

        // Written before the session is known, so under starts of their own; the later rows stand under its start.
        await IndexAsync(storage, Tenant, Session, SessionStorageSeed.Started.AddHours(-3));
        await IndexAsync(storage, Tenant, Session, SessionStorageSeed.Started.AddHours(-2));
        await SessionStorageSeed.SeedAsync(storage);
        await IndexAsync(storage, Tenant, Session, SessionStorageSeed.Started.AddMinutes(1));
        await IndexAsync(storage, Tenant, OtherSession, SessionStorageSeed.Started);
        await IndexAsync(storage, OtherTenant, Session, SessionStorageSeed.Started);

        var expected = await RowsByKeyAsync(tables, Tenant, Session);
        Assert.Equal(3, expected.Count(r => r.StartsWith($"{Constants.TableNames.EventTypeIndex}|{Tenant}_{Script}|", StringComparison.Ordinal)));
        Assert.Equal(2, expected.Count(r => r.StartsWith(Constants.TableNames.CveIndex + "|", StringComparison.Ordinal)));

        var manifest = await BuildManifestAsync(storage);

        var steps = manifest.Steps.Where(s => Indexes.Contains(s.Table)).ToList();
        Assert.Equal(expected, steps.SelectMany(s => s.Rows.Select(r => $"{s.Table}|{r.Pk}|{r.Rk}")).OrderBy(r => r, StringComparer.Ordinal));

        await AssertVerifierSeesOnlyTheSessionAsync(tables, storage, steps);
        Assert.NotEmpty(await RowsByKeyAsync(tables, Tenant, OtherSession));
        Assert.NotEmpty(await RowsByKeyAsync(tables, OtherTenant, Session));
    }

    /// <summary>The app rows whose columns name the session, found without a filter and without looking at the key.</summary>
    private static async Task<List<string>> AppRowsByColumnAsync(AzuriteTables tables, string tenantId, string sessionId)
    {
        var rows = new List<string>();
        await foreach (var row in tables[Constants.TableNames.AppInstallSummaries].QueryAsync<TableEntity>())
        {
            if (row.PartitionKey == tenantId && row.GetString("SessionId") == sessionId)
                rows.Add(row.RowKey);
        }
        return rows.OrderBy(r => r, StringComparer.Ordinal).ToList();
    }

    [Theory, AzuriteStore]
    public async Task A_deletion_finds_every_app_row_of_its_session_and_no_other(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(SessionStorageSeed.Tables);
        var storage = SessionStorageSeed.Storage(tables);
        await SessionStorageSeed.SeedAsync(storage);

        // Names at both ends of the key range and one the key cannot carry as it is, in both channels.
        var names = new[] { " a", "Contoso App/2", "~tilde", "Übersicht", "\uFFFD" };
        // The session ids right before and right after this one are the neighbours in the partition.
        var sessions = new[] { (Tenant, Session), (Tenant, Session[..^1] + "2"), (Tenant, Session[..^1] + "4"), (OtherTenant, Session) };
        foreach (var (tenantId, sessionId) in sessions)
        {
            foreach (var name in names)
            {
                Assert.True(await storage.StoreAppInstallSummaryAsync(new AppInstallSummary
                    { TenantId = tenantId, SessionId = sessionId, AppName = name, StartedAt = SessionStorageSeed.Started }));
                Assert.True(await storage.StoreAppInstallSummaryAsync(new AppInstallSummary
                {
                    TenantId = tenantId, SessionId = sessionId, AppName = name, StartedAt = SessionStorageSeed.Started,
                    Source = AppInstallSources.RealmJoin, InstallScope = "user", AppId = name,
                }));
            }
        }

        var expected = await AppRowsByColumnAsync(tables, Tenant, Session);
        Assert.Equal(2 * names.Length, expected.Count);

        var steps = (await BuildManifestAsync(storage)).Steps.Where(s => s.Table == Constants.TableNames.AppInstallSummaries).ToList();
        Assert.Equal(expected, Assert.Single(steps).Rows.Select(r => r.Rk).OrderBy(r => r, StringComparer.Ordinal));

        await AssertVerifierSeesOnlyTheSessionAsync(tables, storage, steps);
        foreach (var (tenantId, sessionId) in sessions.Skip(1))
            Assert.Equal(2 * names.Length, (await AppRowsByColumnAsync(tables, tenantId, sessionId)).Count);
    }
}

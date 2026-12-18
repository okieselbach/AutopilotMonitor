using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Shared.Models.Deletion;
using Azure.Data.Tables;
using Moq;

namespace AutopilotMonitor.Functions.Tests.SessionCopy;

/// <summary>
/// The copy reads its source through the deletion manifest. A table the manifest gains must get a decision on how it
/// is copied (the copy blocks on an unknown table at run time), and a table the copy lists that no manifest reads is
/// a table it believes it copies but never does.
/// </summary>
public class SessionCopyTablesDriftTests
{
    private const string TenantId = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string SessionId = "cccccccc-0000-4000-8000-000000000003";
    private const string IndexRowKey = "2518000000000000000_" + SessionId;

    [Fact]
    public async Task The_copy_knows_exactly_the_tables_of_the_deletion_manifest()
    {
        var reader = new Mock<ISessionDeletionInventoryReader>();
        reader.Setup(r => r.GetSessionRowAsync(TenantId, SessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TableEntity(TenantId, SessionId) { ["IndexRowKey"] = IndexRowKey });
        reader.Setup(r => r.GetSessionsIndexRowAsync(TenantId, IndexRowKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TableEntity(TenantId, IndexRowKey));
        // Every exact lookup finds a row, so steps that exist only with data (the inventory pair) appear too.
        reader.Setup(r => r.GetEntityOrNullAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string pk, string rk, CancellationToken _) =>
                new TableEntity(pk, rk) { ["SoftwareKeysJson"] = "[]", ["IsCompressed"] = false });
        reader.Setup(r => r.QueryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(NoRows);

        var manifest = await new DeletionManifestBuilder(reader.Object).BuildAsync(
            TenantId, SessionId, "copy", new DeletionActor(), new DeletionRetentionContext());

        var manifestTables = manifest.Steps
            .SelectMany(s => s.Table != null ? new[] { s.Table } : s.Rows.Select(DeletionTombstoneTables.Resolve))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal);
        Assert.Equal(manifestTables, SessionCopyTables.Known.OrderBy(t => t, StringComparer.Ordinal));
    }

    private static async IAsyncEnumerable<TableEntity> NoRows()
    {
        await Task.CompletedTask;
        yield break;
    }
}

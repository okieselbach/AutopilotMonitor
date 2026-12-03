using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.Storage;

/// <summary>
/// The projected reads of <see cref="TableFeedbackRepository"/> against real Table Storage semantics: a query with
/// <c>select</c> returns only the listed columns, the keys included. The mock in <c>TableFeedbackRepositoryTests</c>
/// cannot show what the service leaves out.
/// </summary>
[Trait("Category", Azurite.Category)]
public class FeedbackRepositoryStorageTests
{
    private const string TenantId = "88888888-8888-8888-8888-888888888888";
    private const string Upn = "alice@contoso.invalid";

    private static TableFeedbackRepository Repository(AzuriteTables tables)
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(Constants.TableNames.Feedback)).Returns(tables[Constants.TableNames.Feedback]);
        return new TableFeedbackRepository(
            new TableStorageService(service.Object, NullLogger<TableStorageService>.Instance),
            NullLogger<TableFeedbackRepository>.Instance);
    }

    private static FeedbackEntry General(string upn, DateTime at) => new()
    {
        Upn = upn, TenantId = TenantId, DisplayName = "Alice", Comment = "Please add group tags.", InteractedAt = at,
    };

    [Theory, AzuriteStore]
    public async Task Triage_finds_the_row_by_its_id_and_writes_it(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.Feedback });
        var repo = Repository(tables);
        var general = General(Upn, DateTime.UtcNow);
        await repo.SaveGeneralFeedbackAsync(general);
        var handledAt = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

        var updated = await repo.UpdateTriageAsync(general.FeedbackId!, _ => new FeedbackTriage
        {
            HandledAt = handledAt, HandledBy = "operator@contoso.invalid", AdminNote = "Replied.",
        });

        Assert.Equal(general.FeedbackId, updated!.FeedbackId);
        var stored = Assert.Single(await repo.GetAllAsync());
        Assert.Equal(handledAt, stored.HandledAt);
        Assert.Equal("operator@contoso.invalid", stored.HandledBy);
        Assert.Equal("Replied.", stored.AdminNote);
        Assert.Equal("Please add group tags.", stored.Comment);
    }

    [Theory, AzuriteStore]
    public async Task Counting_general_feedback_counts_that_users_rows_inside_the_window(string store)
    {
        _ = store;
        await using var tables = await AzuriteTables.CreateAsync(new[] { Constants.TableNames.Feedback });
        var repo = Repository(tables);
        var now = DateTime.UtcNow;
        await repo.SaveGeneralFeedbackAsync(General(Upn, now.AddHours(-1)));
        await repo.SaveGeneralFeedbackAsync(General(Upn, now.AddHours(-23)));
        await repo.SaveGeneralFeedbackAsync(General(Upn, now.AddHours(-25)));
        await repo.SaveGeneralFeedbackAsync(General("bob@fabrikam.invalid", now.AddHours(-1)));

        Assert.Equal(2, await repo.CountGeneralFeedbackSinceAsync(Upn, now.AddHours(-24)));
    }
}

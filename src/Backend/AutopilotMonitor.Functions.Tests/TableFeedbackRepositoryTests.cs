using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.DataAccess.TableStorage;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Round-trip + shape-guard coverage for the two partitions in the new <c>Feedback</c>
/// table. Per memory <c>feedback_table_storage_serialization</c>: every new field in
/// <see cref="FeedbackEntry"/> MUST be exercised here so silent drops surface in tests,
/// not in production.
/// <para>
/// The table is intentionally NOT in any offboarding-wipe list — these tests are also the
/// canonical "this storage survives offboarding" contract; if anyone later wires Feedback
/// into <c>TenantOffboardingHandler.DiscriminatorTables</c>, the In-App-survives-offboarding
/// guarantee breaks and the user-feedback Reports tab loses history.
/// </para>
/// </summary>
public class TableFeedbackRepositoryTests
{
    private const string TenantId = "88888888-8888-8888-8888-888888888888";
    private const string Upn = "alice@contoso.invalid";
    private const string HistoryRowKey = "20260519091523123_88888888-8888-8888-8888-888888888888";

    [Fact]
    public async Task InApp_RoundTrips_AllFields()
    {
        var harness = new Harness();
        var entry = new FeedbackEntry
        {
            Upn = Upn,
            TenantId = TenantId,
            DisplayName = "Alice (Contoso)",
            Rating = 4,
            Comment = "Mostly good — desktop arrival detection is a bit slow.",
            Dismissed = false,
            Submitted = true,
            InteractedAt = new DateTime(2026, 5, 19, 9, 15, 23, DateTimeKind.Utc),
        };

        await SaveInApp(harness, entry);

        var fetched = await harness.Sut.GetInAppFeedbackAsync(Upn);
        Assert.NotNull(fetched);
        Assert.Equal(FeedbackEntryType.InApp, fetched!.Type);
        Assert.Equal(Upn, fetched.Upn);
        Assert.Equal(TenantId, fetched.TenantId);
        Assert.Equal("Alice (Contoso)", fetched.DisplayName);
        Assert.Equal(4, fetched.Rating);
        Assert.Equal("Mostly good — desktop arrival detection is a bit slow.", fetched.Comment);
        Assert.False(fetched.Dismissed);
        Assert.True(fetched.Submitted);
        Assert.Equal(entry.InteractedAt, fetched.InteractedAt);
        Assert.Matches(IdShape, fetched.FeedbackId!);
    }

    [Fact]
    public async Task InApp_Save_LowercasesUpn_ForRowKey()
    {
        var harness = new Harness();
        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = "Alice@Contoso.Invalid",
            TenantId = TenantId,
            DisplayName = "Alice",
            Rating = 5,
            Submitted = true,
            InteractedAt = DateTime.UtcNow,
        });

        // Get by lowercased upn must hit. Different-case lookup hits the same row because the
        // function-side endpoint forwards the auth-claim upn verbatim while storage
        // normalises — pin both halves of that contract here.
        var fetchedLower = await harness.Sut.GetInAppFeedbackAsync("alice@contoso.invalid");
        var fetchedMixed = await harness.Sut.GetInAppFeedbackAsync("Alice@Contoso.Invalid");
        Assert.NotNull(fetchedLower);
        Assert.NotNull(fetchedMixed);
    }

    [Fact]
    public async Task InApp_Dismissed_RoundTrips_NullRatingAndNullComment()
    {
        var harness = new Harness();
        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = Upn,
            TenantId = TenantId,
            DisplayName = "Alice",
            Rating = null,
            Comment = null,
            Dismissed = true,
            Submitted = false,
            InteractedAt = DateTime.UtcNow,
        });

        var fetched = await harness.Sut.GetInAppFeedbackAsync(Upn);
        Assert.NotNull(fetched);
        Assert.Null(fetched!.Rating);
        Assert.Null(fetched.Comment);
        Assert.True(fetched.Dismissed);
        Assert.False(fetched.Submitted);
    }

    [Fact]
    public async Task InApp_Get_404_ReturnsNull()
    {
        var harness = new Harness();
        Assert.Null(await harness.Sut.GetInAppFeedbackAsync(Upn));
    }

    [Fact]
    public async Task Offboarding_RoundTrips_AllFields()
    {
        var harness = new Harness();
        var entry = new FeedbackEntry
        {
            HistoryRowKey = HistoryRowKey,
            TenantId = TenantId,
            Upn = Upn,
            DisplayName = "Alice (Contoso)",
            DomainName = "contoso.invalid",
            Comment = "Pricing was too high for our use case.",
            InteractedAt = new DateTime(2026, 5, 19, 9, 20, 0, DateTimeKind.Utc),
        };

        await harness.Sut.SaveOffboardingFeedbackAsync(entry);

        var fetched = await harness.Sut.GetOffboardingFeedbackAsync(HistoryRowKey);
        Assert.NotNull(fetched);
        Assert.Equal(FeedbackEntryType.Offboarding, fetched!.Type);
        Assert.Equal(HistoryRowKey, fetched.HistoryRowKey);
        Assert.Equal(TenantId, fetched.TenantId);
        Assert.Equal(Upn, fetched.Upn);
        Assert.Equal("contoso.invalid", fetched.DomainName);
        Assert.Equal("Pricing was too high for our use case.", fetched.Comment);
        Assert.Equal(entry.InteractedAt, fetched.InteractedAt);
        Assert.Matches(IdShape, fetched.FeedbackId!);
    }

    [Fact]
    public async Task Offboarding_Save_RejectsMissingHistoryRowKey()
    {
        var harness = new Harness();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Sut.SaveOffboardingFeedbackAsync(new FeedbackEntry
            {
                TenantId = TenantId,
                Upn = Upn,
                Comment = "no historyRowKey set",
            }));
    }

    [Fact]
    public async Task Offboarding_Get_RejectsEmptyHistoryRowKey()
    {
        var harness = new Harness();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Sut.GetOffboardingFeedbackAsync(string.Empty));
    }

    [Fact]
    public async Task Save_Stamps_TypeDiscriminator_RegardlessOfCallerSetting()
    {
        // Defensive: callers may forget to set Type; the repo MUST stamp the partition's own
        // discriminator on every save so a misrouted Save can never poison the other partition.
        var harness = new Harness();
        await SaveInApp(harness, new FeedbackEntry
        {
            Type = "WRONG",  // caller error
            Upn = Upn,
            TenantId = TenantId,
            DisplayName = "Alice",
            Rating = 5,
            Submitted = true,
            InteractedAt = DateTime.UtcNow,
        });
        var fetched = await harness.Sut.GetInAppFeedbackAsync(Upn);
        Assert.Equal(FeedbackEntryType.InApp, fetched!.Type);

        await harness.Sut.SaveOffboardingFeedbackAsync(new FeedbackEntry
        {
            Type = "WRONG",
            HistoryRowKey = HistoryRowKey,
            TenantId = TenantId,
            Upn = Upn,
            Comment = "x",
            InteractedAt = DateTime.UtcNow,
        });
        var offb = await harness.Sut.GetOffboardingFeedbackAsync(HistoryRowKey);
        Assert.Equal(FeedbackEntryType.Offboarding, offb!.Type);
    }

    [Fact]
    public async Task GetAllAsync_ReturnsBothPartitions_WithDiscriminator()
    {
        // Reports page reads via GetAllAsync and filters client-side by Type. Confirm the
        // mixed-partition return shape works end-to-end.
        var harness = new Harness();

        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = "alice@contoso.invalid",
            TenantId = TenantId,
            DisplayName = "Alice",
            Rating = 5,
            Submitted = true,
            InteractedAt = DateTime.UtcNow,
        });
        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = "bob@fabrikam.invalid",
            TenantId = "99999999-9999-9999-9999-999999999999",
            DisplayName = "Bob",
            Rating = null,
            Dismissed = true,
            InteractedAt = DateTime.UtcNow,
        });
        await harness.Sut.SaveOffboardingFeedbackAsync(new FeedbackEntry
        {
            HistoryRowKey = HistoryRowKey,
            TenantId = TenantId,
            Upn = "alice@contoso.invalid",
            DisplayName = "Alice",
            DomainName = "contoso.invalid",
            Comment = "Pricing too high.",
            InteractedAt = DateTime.UtcNow,
        });

        var all = await harness.Sut.GetAllAsync();

        var inApp = all.Where(e => e.Type == FeedbackEntryType.InApp).ToList();
        var offb = all.Where(e => e.Type == FeedbackEntryType.Offboarding).ToList();

        Assert.Equal(2, inApp.Count);
        Assert.Single(offb);
        Assert.Equal("contoso.invalid", offb[0].DomainName);
        Assert.Equal(HistoryRowKey, offb[0].HistoryRowKey);
    }

    // ── In-App: dismissal count and the conditional write ───────────────────

    [Fact]
    public async Task InApp_DismissCount_RoundTrips()
    {
        var harness = new Harness();
        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 2,
            InteractedAt = DateTime.UtcNow,
        });

        Assert.Equal(2, (await harness.Sut.GetInAppFeedbackAsync(Upn))!.DismissCount);
    }

    [Theory]
    [InlineData(true, false, 1)]  // dismissed before the count existed → one recorded dismissal
    [InlineData(false, true, 0)]  // rated
    public async Task InApp_RowsWithoutCount_ReadAsAtMostOneDismissal(bool dismissed, bool submitted, int expected)
    {
        var harness = new Harness();
        harness.Seed(new TableEntity("InApp", Upn)
        {
            ["TenantId"] = TenantId,
            ["DisplayName"] = "Alice",
            ["Dismissed"] = dismissed,
            ["Submitted"] = submitted,
            ["InteractedAt"] = new DateTime(2026, 4, 18, 2, 12, 0, DateTimeKind.Utc),
        });

        Assert.Equal(expected, (await harness.Sut.GetInAppFeedbackAsync(Upn))!.DismissCount);
    }

    [Fact]
    public async Task UpdateInApp_DecisionNull_WritesNothing()
    {
        var harness = new Harness();

        var written = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => null);

        Assert.Null(written);
        Assert.Null(await harness.Sut.GetInAppFeedbackAsync(Upn));
    }

    [Fact]
    public async Task UpdateInApp_ConcurrentWrite_DecidesAgainOnTheStoredRow()
    {
        // Tab A rates while tab B's dismissal is in flight: B read the row before A wrote, so its
        // conditional write fails and B decides again on A's rating — which a dismissal never replaces.
        var harness = new Harness();
        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 1,
            InteractedAt = DateTime.UtcNow.AddDays(-61),
        });
        harness.BeforeNextWrite = () => harness.Seed(new TableEntity("InApp", Upn)
        {
            ["TenantId"] = TenantId, ["DisplayName"] = "Alice", ["Rating"] = 5, ["Comment"] = "Great",
            ["Dismissed"] = false, ["Submitted"] = true, ["DismissCount"] = 1, ["InteractedAt"] = DateTime.UtcNow,
        });
        var decisions = 0;

        var written = await harness.Sut.UpdateInAppFeedbackAsync(Upn, current =>
        {
            decisions++;
            return current!.Submitted ? null : new FeedbackEntry
            {
                Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 2,
                InteractedAt = DateTime.UtcNow,
            };
        });

        Assert.Null(written);
        Assert.Equal(2, decisions);
        var stored = await harness.Sut.GetInAppFeedbackAsync(Upn);
        Assert.True(stored!.Submitted);
        Assert.Equal(5, stored.Rating);
    }

    private static async Task SaveInApp(Harness harness, FeedbackEntry entry)
        => await harness.Sut.UpdateInAppFeedbackAsync(entry.Upn, _ => entry);

    // ── FeedbackId: minted once per row, kept by every later write ───────────

    private const string IdShape = "^[0-9a-f]{12}$";

    [Fact]
    public async Task InApp_SecondAnswer_KeepsTheIdOfTheFirst()
    {
        // The row is rewritten whole on every answer; the id must survive the Replace.
        var harness = new Harness();
        var first = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 1,
            InteractedAt = DateTime.UtcNow.AddDays(-61),
        });
        var second = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Rating = 4, Submitted = true, DismissCount = 1,
            InteractedAt = DateTime.UtcNow,
        });

        Assert.Matches(IdShape, first!.FeedbackId!);
        Assert.Equal(first.FeedbackId, second!.FeedbackId);
        Assert.Equal(first.FeedbackId, (await harness.Sut.GetInAppFeedbackAsync(Upn))!.FeedbackId);
        Assert.Equal(first.FeedbackId, harness.SingleRow("InApp").GetString("FeedbackId"));
    }

    [Fact]
    public async Task InApp_RowWithoutId_GetsOneOnItsNextWrite()
    {
        var harness = new Harness();
        harness.Seed(new TableEntity("InApp", Upn)
        {
            ["TenantId"] = TenantId, ["DisplayName"] = "Alice", ["Dismissed"] = true, ["Submitted"] = false,
            ["DismissCount"] = 1, ["InteractedAt"] = DateTime.UtcNow.AddDays(-61),
        });
        Assert.Null((await harness.Sut.GetInAppFeedbackAsync(Upn))!.FeedbackId);

        var written = await harness.Sut.UpdateInAppFeedbackAsync(Upn, current => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = current!.DismissCount + 1,
            InteractedAt = DateTime.UtcNow,
        });

        Assert.Matches(IdShape, written!.FeedbackId!);
        Assert.Equal(written.FeedbackId, harness.SingleRow("InApp").GetString("FeedbackId"));
    }

    [Fact]
    public async Task InApp_IdFromTheCaller_IsIgnored()
    {
        // The repository owns the id: a decision that carries one cannot replace the stored id.
        var harness = new Harness();
        var first = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 1,
            InteractedAt = DateTime.UtcNow,
        });
        var second = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 2,
            InteractedAt = DateTime.UtcNow, FeedbackId = "ffffffffffff",
        });

        Assert.Equal(first!.FeedbackId, second!.FeedbackId);
    }

    [Fact]
    public async Task Offboarding_SecondComment_KeepsTheIdOfTheFirst()
    {
        var harness = new Harness();
        FeedbackEntry Comment(string text) => new()
        {
            HistoryRowKey = HistoryRowKey, TenantId = TenantId, Upn = Upn, DisplayName = "Alice", Comment = text,
            InteractedAt = DateTime.UtcNow,
        };
        var first = Comment("Too expensive.");
        await harness.Sut.SaveOffboardingFeedbackAsync(first);
        var second = Comment("Too expensive for our size.");
        await harness.Sut.SaveOffboardingFeedbackAsync(second);

        Assert.Matches(IdShape, first.FeedbackId!);
        Assert.Equal(first.FeedbackId, second.FeedbackId);
        var stored = await harness.Sut.GetOffboardingFeedbackAsync(HistoryRowKey);
        Assert.Equal("Too expensive for our size.", stored!.Comment);
        Assert.Equal(first.FeedbackId, stored.FeedbackId);
    }

    [Fact]
    public async Task GetAll_EveryKind_CarriesItsOwnId()
    {
        var harness = new Harness();
        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Rating = 5, Submitted = true, InteractedAt = DateTime.UtcNow,
        });
        await harness.Sut.SaveOffboardingFeedbackAsync(new FeedbackEntry
        {
            HistoryRowKey = HistoryRowKey, TenantId = TenantId, Upn = Upn, Comment = "x", InteractedAt = DateTime.UtcNow,
        });
        await harness.Sut.SaveGeneralFeedbackAsync(new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Comment = "y", InteractedAt = DateTime.UtcNow,
        });

        var all = await harness.Sut.GetAllAsync();

        Assert.Equal(3, all.Count);
        Assert.All(all, e => Assert.Matches(IdShape, e.FeedbackId!));
        Assert.Equal(3, all.Select(e => e.FeedbackId).Distinct().Count());
    }

    // ── General (help-menu feedback) ────────────────────────────────────────

    [Fact]
    public async Task General_RoundTrips_AllFields_WithNewestFirstRowKey()
    {
        var harness = new Harness();
        var at = new DateTime(2026, 10, 5, 9, 30, 0, DateTimeKind.Utc);
        var entry = new FeedbackEntry
        {
            Upn = "Alice@Contoso.Invalid",
            TenantId = TenantId,
            DisplayName = "Alice (Contoso)",
            DomainName = "contoso.invalid",
            Comment = "The timeline filter could remember my choice.",
            ContactEmail = "alice.support@contoso.invalid",
            InteractedAt = at,
        };

        await harness.Sut.SaveGeneralFeedbackAsync(entry);

        var fetched = Assert.Single(await harness.Sut.GetAllAsync());
        Assert.Equal(FeedbackEntryType.General, fetched.Type);
        Assert.Equal(entry.FeedbackId, fetched.FeedbackId);
        Assert.Matches(IdShape, fetched.FeedbackId!);
        Assert.Equal($"{DateTime.MaxValue.Ticks - at.Ticks:D19}_{fetched.FeedbackId}", harness.SingleRow("General").RowKey);
        Assert.Equal("alice@contoso.invalid", fetched.Upn);
        Assert.Equal(TenantId, fetched.TenantId);
        Assert.Equal("Alice (Contoso)", fetched.DisplayName);
        Assert.Equal("contoso.invalid", fetched.DomainName);
        Assert.Equal("The timeline filter could remember my choice.", fetched.Comment);
        Assert.Equal("alice.support@contoso.invalid", fetched.ContactEmail);
        Assert.Equal(at, fetched.InteractedAt);
    }

    [Fact]
    public async Task General_EverySubmission_IsItsOwnRow()
    {
        // Unlike the in-app rating (one row per user), a second message never replaces the first.
        var harness = new Harness();
        var at = DateTime.UtcNow;
        for (var i = 0; i < 2; i++)
        {
            await harness.Sut.SaveGeneralFeedbackAsync(new FeedbackEntry
            {
                Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Comment = $"Message {i}", InteractedAt = at,
            });
        }

        var all = await harness.Sut.GetAllAsync();
        Assert.Equal(2, all.Count(e => e.Type == FeedbackEntryType.General));
    }

    [Fact]
    public async Task CountGeneralFeedbackSince_CountsOnlyThatUser_InsideTheWindow()
    {
        var harness = new Harness();
        var now = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
        async Task Save(string upn, DateTime at) => await harness.Sut.SaveGeneralFeedbackAsync(new FeedbackEntry
        {
            Upn = upn, TenantId = TenantId, DisplayName = "x", Comment = "c", InteractedAt = at,
        });
        await Save(Upn, now.AddHours(-1));
        await Save(Upn, now.AddHours(-23));
        await Save(Upn, now.AddHours(-24));               // exactly at the window start → counted
        await Save(Upn, now.AddHours(-25));               // outside
        await Save("bob@fabrikam.invalid", now.AddHours(-1));
        await SaveInApp(harness, new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "x", Rating = 5, Submitted = true, InteractedAt = now,
        });

        var count = await harness.Sut.CountGeneralFeedbackSinceAsync("ALICE@contoso.invalid", now.AddHours(-24));

        Assert.Equal(3, count);
        Assert.Contains("PartitionKey eq 'General'", harness.LastFilter);
        Assert.Contains("Upn eq 'alice@contoso.invalid'", harness.LastFilter);
        Assert.Contains($"RowKey lt '{(DateTime.MaxValue.Ticks - now.AddHours(-24).AddTicks(-1).Ticks):D19}'", harness.LastFilter);
    }

    [Fact]
    public async Task CountGeneralFeedbackSince_EscapesQuotesInTheUpn()
    {
        var harness = new Harness();

        await harness.Sut.CountGeneralFeedbackSinceAsync("o'brien@contoso.invalid", DateTime.UtcNow.AddHours(-24));

        Assert.Contains("Upn eq 'o''brien@contoso.invalid'", harness.LastFilter);
    }

    // ── Operator triage: written only by UpdateTriageAsync, carried by the sender's writes ──

    private static readonly DateTime HandledAt = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    private static FeedbackTriage Done(string? note = null)
        => new() { HandledAt = HandledAt, HandledBy = "operator@contoso.invalid", AdminNote = note };

    private static FeedbackEntry OffboardingComment(string text) => new()
    {
        HistoryRowKey = HistoryRowKey, TenantId = TenantId, Upn = Upn, DisplayName = "Alice", Comment = text,
        InteractedAt = DateTime.UtcNow,
    };

    private static async Task<FeedbackEntry> SaveGeneral(Harness harness, string text)
    {
        var entry = new FeedbackEntry { Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Comment = text };
        await harness.Sut.SaveGeneralFeedbackAsync(entry);
        return entry;
    }

    [Fact]
    public async Task Triage_RoundTrips_OnEveryKind()
    {
        var harness = new Harness();
        var rating = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Rating = 2, Comment = "Slow.", Submitted = true,
            InteractedAt = DateTime.UtcNow,
        });
        var farewell = OffboardingComment("Too expensive.");
        await harness.Sut.SaveOffboardingFeedbackAsync(farewell);
        var general = await SaveGeneral(harness, "Please add group tags.");

        foreach (var id in new[] { rating!.FeedbackId!, farewell.FeedbackId!, general.FeedbackId! })
        {
            var updated = await harness.Sut.UpdateTriageAsync(id, _ => Done($"note {id}"));
            Assert.Equal(id, updated!.FeedbackId);
            Assert.Equal(HandledAt, updated.HandledAt);
        }

        var all = await harness.Sut.GetAllAsync();
        Assert.Equal(3, all.Count);
        Assert.All(all, e =>
        {
            Assert.Equal(HandledAt, e.HandledAt);
            Assert.Equal("operator@contoso.invalid", e.HandledBy);
            Assert.Equal($"note {e.FeedbackId}", e.AdminNote);
        });
        Assert.Equal("Slow.", all.Single(e => e.Type == FeedbackEntryType.InApp).Comment);
        Assert.Equal("Too expensive.", all.Single(e => e.Type == FeedbackEntryType.Offboarding).Comment);
        Assert.Equal("Please add group tags.", all.Single(e => e.Type == FeedbackEntryType.General).Comment);
    }

    [Fact]
    public async Task Triage_FindsTheRowByItsIdColumn()
    {
        var harness = new Harness();
        var general = await SaveGeneral(harness, "Hello.");

        await harness.Sut.UpdateTriageAsync(general.FeedbackId!, _ => Done());

        Assert.Equal($"FeedbackId eq '{general.FeedbackId}'", harness.LastFilter);
    }

    [Fact]
    public async Task Triage_UnknownId_ReturnsNull_AndDecidesNothing()
    {
        var harness = new Harness();
        await SaveGeneral(harness, "Hello.");
        var decisions = 0;

        var result = await harness.Sut.UpdateTriageAsync("ffffffffffff", _ => { decisions++; return Done(); });

        Assert.Null(result);
        Assert.Equal(0, decisions);
    }

    [Fact]
    public async Task Triage_DecisionNull_WritesNothing_AndReturnsTheStoredEntry()
    {
        var harness = new Harness();
        var general = await SaveGeneral(harness, "Hello.");
        var etag = harness.SingleRow("General").ETag;

        var result = await harness.Sut.UpdateTriageAsync(general.FeedbackId!, _ => null);

        Assert.Equal("Hello.", result!.Comment);
        Assert.Null(result.HandledAt);
        Assert.Equal(etag, harness.SingleRow("General").ETag);
    }

    [Fact]
    public async Task Triage_Clearing_RemovesTheColumns()
    {
        var harness = new Harness();
        var general = await SaveGeneral(harness, "Hello.");
        await harness.Sut.UpdateTriageAsync(general.FeedbackId!, _ => Done("Replied."));

        var cleared = await harness.Sut.UpdateTriageAsync(general.FeedbackId!, _ => new FeedbackTriage());

        Assert.Null(cleared!.HandledAt);
        Assert.Null(cleared.AdminNote);
        var row = harness.SingleRow("General");
        Assert.False(row.ContainsKey("HandledAt"));
        Assert.False(row.ContainsKey("HandledBy"));
        Assert.False(row.ContainsKey("AdminNote"));
    }

    [Fact]
    public async Task Triage_KeepsColumnsItDoesNotKnow()
    {
        var harness = new Harness();
        var general = await SaveGeneral(harness, "Hello.");
        harness.SingleRow("General")["WrittenByANewerBackend"] = "kept";

        await harness.Sut.UpdateTriageAsync(general.FeedbackId!, _ => Done());

        Assert.Equal("kept", harness.SingleRow("General").GetString("WrittenByANewerBackend"));
    }

    [Fact]
    public async Task Triage_ConcurrentSenderWrite_DecidesAgainOnTheStoredRow()
    {
        // The sender replaces the farewell comment between the operator's read and write: the conditional write
        // fails, the operator's decision runs again on the new row, and the new text survives.
        var harness = new Harness();
        var farewell = OffboardingComment("Too expensive.");
        await harness.Sut.SaveOffboardingFeedbackAsync(farewell);
        harness.BeforeNextWrite = () =>
        {
            var newer = harness.SingleRow("Offboarding");
            harness.Seed(new TableEntity(newer.PartitionKey, newer.RowKey)
            {
                ["TenantId"] = TenantId, ["Upn"] = Upn, ["DisplayName"] = "Alice", ["Comment"] = "Too expensive for us.",
                ["InteractedAt"] = DateTime.UtcNow, ["FeedbackId"] = farewell.FeedbackId,
            });
        };
        var seen = new List<string?>();

        var result = await harness.Sut.UpdateTriageAsync(farewell.FeedbackId!, current =>
        {
            seen.Add(current.Comment);
            return Done("Asked for details.");
        });

        Assert.Equal(new[] { "Too expensive.", "Too expensive for us." }, seen);
        Assert.Equal("Too expensive for us.", result!.Comment);
        Assert.Equal("Asked for details.", result.AdminNote);
        Assert.Equal("Too expensive for us.", harness.SingleRow("Offboarding").GetString("Comment"));
    }

    [Fact]
    public async Task Triage_RowThatKeepsChanging_Throws()
    {
        var harness = new Harness();
        var general = await SaveGeneral(harness, "Hello.");
        var decisions = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Sut.UpdateTriageAsync(general.FeedbackId!, _ =>
        {
            decisions++;
            // Another writer lands before every write.
            harness.BeforeNextWrite = () => harness.Seed(harness.SingleRow("General"));
            return Done();
        }));
        Assert.True(decisions > 1);
    }

    [Fact]
    public async Task Offboarding_SecondComment_KeepsTheNote_AndReopensTheEntry()
    {
        var harness = new Harness();
        var first = OffboardingComment("Too expensive.");
        await harness.Sut.SaveOffboardingFeedbackAsync(first);
        await harness.Sut.UpdateTriageAsync(first.FeedbackId!, _ => Done("Offered a discount."));

        await harness.Sut.SaveOffboardingFeedbackAsync(OffboardingComment("Too expensive for our size."));

        var stored = await harness.Sut.GetOffboardingFeedbackAsync(HistoryRowKey);
        Assert.Equal("Too expensive for our size.", stored!.Comment);
        Assert.Equal("Offered a discount.", stored.AdminNote);
        Assert.Null(stored.HandledAt);
        Assert.Null(stored.HandledBy);
    }

    [Fact]
    public async Task Offboarding_SameCommentAgain_StaysDone()
    {
        var harness = new Harness();
        var first = OffboardingComment("Too expensive.");
        await harness.Sut.SaveOffboardingFeedbackAsync(first);
        await harness.Sut.UpdateTriageAsync(first.FeedbackId!, _ => Done());

        await harness.Sut.SaveOffboardingFeedbackAsync(OffboardingComment("Too expensive."));

        var stored = await harness.Sut.GetOffboardingFeedbackAsync(HistoryRowKey);
        Assert.Equal(HandledAt, stored!.HandledAt);
        Assert.Equal("operator@contoso.invalid", stored.HandledBy);
    }

    [Fact]
    public async Task Offboarding_TriageBetweenReadAndWrite_IsCarried()
    {
        // The operator's triage lands between the sender's read and write: the sender's conditional write fails,
        // reads again and carries the note.
        var harness = new Harness();
        var first = OffboardingComment("Too expensive.");
        await harness.Sut.SaveOffboardingFeedbackAsync(first);
        harness.BeforeNextWrite = () =>
        {
            var row = harness.SingleRow("Offboarding");
            row["AdminNote"] = "Call them.";
            harness.Seed(row);
        };

        await harness.Sut.SaveOffboardingFeedbackAsync(OffboardingComment("Too expensive for our size."));

        var stored = await harness.Sut.GetOffboardingFeedbackAsync(HistoryRowKey);
        Assert.Equal("Too expensive for our size.", stored!.Comment);
        Assert.Equal("Call them.", stored.AdminNote);
        Assert.Equal(first.FeedbackId, stored.FeedbackId);
    }

    [Fact]
    public async Task InApp_Rewrite_KeepsTheNote_AndReopensOnNewText()
    {
        var harness = new Harness();
        var dismissal = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 1,
            InteractedAt = DateTime.UtcNow.AddDays(-61),
        });
        await harness.Sut.UpdateTriageAsync(dismissal!.FeedbackId!, _ => Done("Test tenant."));

        var again = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Dismissed = true, DismissCount = 2,
            InteractedAt = DateTime.UtcNow,
        });
        Assert.Equal(HandledAt, again!.HandledAt); // no comment before or after: still the same text
        Assert.Equal("Test tenant.", again.AdminNote);

        var rated = await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Rating = 3, Comment = "Okay.", Submitted = true,
            DismissCount = 2, InteractedAt = DateTime.UtcNow,
        });
        Assert.Null(rated!.HandledAt);
        Assert.Equal("Test tenant.", rated.AdminNote);
        Assert.Equal("Test tenant.", harness.SingleRow("InApp").GetString("AdminNote"));
    }

    [Fact]
    public async Task SenderWrites_CannotSetTriage()
    {
        // Only UpdateTriageAsync writes the triage columns; values on an entry a sender path saves are ignored.
        var harness = new Harness();
        var triageOnEntry = new FeedbackEntry
        {
            Upn = Upn, TenantId = TenantId, DisplayName = "Alice", Rating = 5, Comment = "Great", Submitted = true,
            InteractedAt = DateTime.UtcNow, HandledAt = HandledAt, HandledBy = "someone", AdminNote = "forged",
        };
        await harness.Sut.UpdateInAppFeedbackAsync(Upn, _ => triageOnEntry);
        var farewell = OffboardingComment("Bye.");
        farewell.AdminNote = "forged";
        await harness.Sut.SaveOffboardingFeedbackAsync(farewell);
        var general = new FeedbackEntry { Upn = Upn, TenantId = TenantId, Comment = "Hi.", AdminNote = "forged", HandledAt = HandledAt };
        await harness.Sut.SaveGeneralFeedbackAsync(general);

        Assert.All(await harness.Sut.GetAllAsync(), e =>
        {
            Assert.Null(e.HandledAt);
            Assert.Null(e.HandledBy);
            Assert.Null(e.AdminNote);
        });
    }

    // ── Harness — minimal TableClient mock with a (PK,RK) → TableEntity store ──

    private sealed class Harness
    {
        public TableFeedbackRepository Sut { get; }

        private readonly Dictionary<(string Pk, string Rk), TableEntity> _store = new();

        /// <summary>Filter of the last QueryAsync call (the mock itself ignores it and returns every row).</summary>
        public string? LastFilter { get; private set; }

        /// <summary>Runs once just before the next Add/Update — a concurrent writer between read and write.</summary>
        public Action? BeforeNextWrite { get; set; }

        /// <summary>The one stored row of a partition.</summary>
        public TableEntity SingleRow(string partitionKey) => _store.Values.Single(e => e.PartitionKey == partitionKey);

        /// <summary>Stores a row as another writer would (fresh ETag).</summary>
        public void Seed(TableEntity entity)
        {
            entity.ETag = new ETag(Guid.NewGuid().ToString("N"));
            _store[(entity.PartitionKey, entity.RowKey)] = entity;
        }

        /// <summary>
        /// What Table Storage returns for a projection: only the named columns, PartitionKey and RowKey included
        /// (Storage/FeedbackRepositoryStorageTests pins this on the emulator).
        /// </summary>
        private static TableEntity Project(TableEntity row, IEnumerable<string> select)
        {
            var names = select.ToHashSet(StringComparer.Ordinal);
            var projected = new TableEntity { ETag = row.ETag };
            foreach (var (name, value) in row)
            {
                if (names.Contains(name))
                    projected[name] = value;
            }
            return projected;
        }

        private void RunBeforeWrite()
        {
            var hook = BeforeNextWrite;
            BeforeNextWrite = null;
            hook?.Invoke();
        }

        public Harness()
        {
            var mockTableClient = new Mock<TableClient>();

            mockTableClient
                .Setup(c => c.AddEntityAsync(It.IsAny<TableEntity>(), It.IsAny<CancellationToken>()))
                .Returns<TableEntity, CancellationToken>((e, _) =>
                {
                    RunBeforeWrite();
                    if (_store.ContainsKey((e.PartitionKey, e.RowKey)))
                        throw new RequestFailedException(409, "Conflict", "EntityAlreadyExists", null);
                    Seed(e);
                    return Task.FromResult(new Mock<Response>().Object);
                });

            mockTableClient
                .Setup(c => c.UpdateEntityAsync(
                    It.IsAny<TableEntity>(), It.IsAny<ETag>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
                .Returns<TableEntity, ETag, TableUpdateMode, CancellationToken>((e, ifMatch, _, _) =>
                {
                    RunBeforeWrite();
                    if (!_store.TryGetValue((e.PartitionKey, e.RowKey), out var current))
                        throw new RequestFailedException(404, "NotFound", "ResourceNotFound", null);
                    if (current.ETag != ifMatch)
                        throw new RequestFailedException(412, "Precondition Failed", "UpdateConditionNotSatisfied", null);
                    Seed(e);
                    return Task.FromResult(new Mock<Response>().Object);
                });

            mockTableClient
                .Setup(c => c.UpsertEntityAsync(
                    It.IsAny<TableEntity>(),
                    It.IsAny<TableUpdateMode>(),
                    It.IsAny<CancellationToken>()))
                .Returns<TableEntity, TableUpdateMode, CancellationToken>((e, _, _) =>
                {
                    _store[(e.PartitionKey, e.RowKey)] = e;
                    return Task.FromResult(new Mock<Response>().Object);
                });

            mockTableClient
                .Setup(c => c.GetEntityAsync<TableEntity>(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<IEnumerable<string>>(),
                    It.IsAny<CancellationToken>()))
                .Returns<string, string, IEnumerable<string>, CancellationToken>((pk, rk, _, _) =>
                {
                    if (!_store.TryGetValue((pk, rk), out var entity))
                        throw new RequestFailedException(404, "NotFound", "ResourceNotFound", null);
                    return Task.FromResult(Response.FromValue(entity, new Mock<Response>().Object));
                });

            // QueryAsync — ignores the filter (recorded for assertions), returns all stored entities, projected as the
            // service projects them.
            mockTableClient
                .Setup(c => c.QueryAsync<TableEntity>(
                    It.IsAny<string>(),
                    It.IsAny<int?>(),
                    It.IsAny<IEnumerable<string>>(),
                    It.IsAny<CancellationToken>()))
                .Returns<string, int?, IEnumerable<string>, CancellationToken>((filter, _, select, _) =>
                {
                    LastFilter = filter;
                    var rows = _store.Values.Select(row => select == null ? row : Project(row, select)).ToList();
                    return AsyncPageable<TableEntity>.FromPages(new[]
                    {
                        Page<TableEntity>.FromValues(rows, null, new Mock<Response>().Object),
                    });
                });

            var mockServiceClient = new Mock<TableServiceClient>();
            mockServiceClient.Setup(s => s.GetTableClient(It.IsAny<string>()))
                .Returns(mockTableClient.Object);

            var storage = new TableStorageService(
                mockServiceClient.Object,
                NullLogger<TableStorageService>.Instance);
            Sut = new TableFeedbackRepository(storage, NullLogger<TableFeedbackRepository>.Instance);
        }
    }
}

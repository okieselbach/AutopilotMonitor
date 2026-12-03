using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Feedback;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The operator's triage of one feedback entry (PATCH global/feedback/{feedbackId}) without the HTTP shell: request
/// validation, the decision on the stored row and the outcomes the handler maps to 400 / 404 / 409.
/// </summary>
public sealed class UpdateFeedbackTriageFunctionTests
{
    private const string Id = "0123456789ab";
    private const string Operator = "operator@contoso.invalid";
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static (UpdateFeedbackTriageFunction Sut, FakeFeedbackRepository Repo) Create(FeedbackEntry? stored = null)
    {
        var repo = new FakeFeedbackRepository
        {
            Entry = stored ?? new FeedbackEntry { Type = FeedbackEntryType.General, FeedbackId = Id, Comment = "Hello." },
        };
        return (new UpdateFeedbackTriageFunction(NullLogger<UpdateFeedbackTriageFunction>.Instance, repo), repo);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789")]        // too short
    [InlineData("0123456789AB")]      // upper case
    [InlineData("0123456789ab0")]     // too long
    [InlineData("0123456789a'")]      // would reach the OData filter
    public async Task InvalidId_IsRejected_BeforeTheStore(string id)
    {
        var (sut, repo) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.ProcessAsync(id, new UpdateFeedbackTriageRequest { Handled = true }, Operator, Now));
        Assert.Equal(0, repo.Calls);
    }

    [Fact]
    public async Task EmptyRequest_IsRejected()
    {
        var (sut, repo) = Create();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.ProcessAsync(Id, new UpdateFeedbackTriageRequest(), Operator, Now));
        Assert.Equal(0, repo.Calls);
    }

    [Fact]
    public async Task NoteOverTheLimit_IsRejected_NeverCut()
    {
        var (sut, repo) = Create();
        var max = Constants.SubmissionLimits.FeedbackTextMaxChars;

        await Assert.ThrowsAsync<ArgumentException>(() => sut.ProcessAsync(
            Id, new UpdateFeedbackTriageRequest { AdminNote = new string('x', max + 1) }, Operator, Now));
        Assert.Equal(0, repo.Calls);

        // Surrounding whitespace does not count against the limit.
        var stored = await sut.ProcessAsync(
            Id, new UpdateFeedbackTriageRequest { AdminNote = $"  {new string('x', max)}  " }, Operator, Now);
        Assert.Equal(max, stored.AdminNote!.Length);
    }

    [Fact]
    public async Task UnknownId_IsNotFound()
    {
        var (sut, _) = Create();

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            sut.ProcessAsync("ffffffffffff", new UpdateFeedbackTriageRequest { Handled = true }, Operator, Now));
    }

    [Fact]
    public async Task RowThatKeepsChanging_SurfacesAsConflict()
    {
        var (sut, repo) = Create();
        repo.Throw = new InvalidOperationException("kept changing");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ProcessAsync(Id, new UpdateFeedbackTriageRequest { Handled = true }, Operator, Now));
    }

    [Fact]
    public async Task Done_StampsTheOperatorAndTime_AndKeepsTheNote()
    {
        var (sut, repo) = Create(new FeedbackEntry { FeedbackId = Id, Comment = "Hello.", AdminNote = "Seen." });

        var stored = await sut.ProcessAsync(Id, new UpdateFeedbackTriageRequest { Handled = true }, Operator, Now);

        Assert.Equal(Now, stored.HandledAt);
        Assert.Equal(Operator, stored.HandledBy);
        Assert.Equal("Seen.", stored.AdminNote);
        Assert.Equal(1, repo.Writes);
    }

    [Fact]
    public async Task DoneAgain_KeepsTheFirstStamp_AndWritesNothing()
    {
        var first = Now.AddDays(-2);
        var (sut, repo) = Create(new FeedbackEntry
        {
            FeedbackId = Id, Comment = "Hello.", HandledAt = first, HandledBy = "first@contoso.invalid",
        });

        var stored = await sut.ProcessAsync(Id, new UpdateFeedbackTriageRequest { Handled = true }, Operator, Now);

        Assert.Equal(first, stored.HandledAt);
        Assert.Equal("first@contoso.invalid", stored.HandledBy);
        Assert.Equal(0, repo.Writes);
    }

    [Fact]
    public async Task Reopen_ClearsTheStamp_AndKeepsTheNote()
    {
        var (sut, _) = Create(new FeedbackEntry
        {
            FeedbackId = Id, Comment = "Hello.", HandledAt = Now.AddDays(-1), HandledBy = Operator, AdminNote = "Seen.",
        });

        var stored = await sut.ProcessAsync(Id, new UpdateFeedbackTriageRequest { Handled = false }, Operator, Now);

        Assert.Null(stored.HandledAt);
        Assert.Null(stored.HandledBy);
        Assert.Equal("Seen.", stored.AdminNote);
    }

    [Fact]
    public async Task Note_IsTrimmed_LeavesTheMark_AndEmptyRemovesIt()
    {
        var (sut, _) = Create(new FeedbackEntry
        {
            FeedbackId = Id, Comment = "Hello.", HandledAt = Now.AddDays(-1), HandledBy = Operator,
        });

        var noted = await sut.ProcessAsync(Id, new UpdateFeedbackTriageRequest { AdminNote = "  Replied 03.12.\n" }, Operator, Now);
        Assert.Equal("Replied 03.12.", noted.AdminNote);
        Assert.Equal(Now.AddDays(-1), noted.HandledAt);

        var removed = await sut.ProcessAsync(Id, new UpdateFeedbackTriageRequest { AdminNote = "   " }, Operator, Now);
        Assert.Null(removed.AdminNote);
        Assert.Equal(Now.AddDays(-1), removed.HandledAt);
    }

    [Fact]
    public async Task DoneAndNote_InOneRequest()
    {
        var (sut, repo) = Create();

        var stored = await sut.ProcessAsync(
            Id, new UpdateFeedbackTriageRequest { Handled = true, AdminNote = "B-abc" }, Operator, Now);

        Assert.Equal(Now, stored.HandledAt);
        Assert.Equal("B-abc", stored.AdminNote);
        Assert.Equal(1, repo.Writes);
    }

    // ── The one wire projection (list and triage answer) ─────────────────────────────

    [Fact]
    public void ToWire_ProjectsTheTriage_AndTheInAppOnlyCount()
    {
        var handledAt = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
        var inApp = FeedbackWire.ToWire(new FeedbackEntry
        {
            Type = FeedbackEntryType.InApp, Upn = "alice@contoso.invalid", Rating = 4, Comment = "Good.",
            Submitted = true, DismissCount = 1, FeedbackId = Id, HandledAt = handledAt, HandledBy = Operator,
            AdminNote = "Thanked.",
        });
        var general = FeedbackWire.ToWire(new FeedbackEntry
        {
            Type = FeedbackEntryType.General, Comment = "Hi.", ContactEmail = "a@contoso.invalid", DismissCount = 3,
        });

        Assert.Equal(1, inApp.DismissCount);
        Assert.Equal("2026-12-03T09:00:00.0000000Z", inApp.HandledAt);
        Assert.Equal(Operator, inApp.HandledBy);
        Assert.Equal("Thanked.", inApp.AdminNote);
        Assert.Null(general.DismissCount);
        Assert.Null(general.HandledAt);
        Assert.Null(general.HandledBy);
        Assert.Null(general.AdminNote);
        Assert.Equal("a@contoso.invalid", general.ContactEmail);
    }

    /// <summary>Applies the decision to one in-memory entry, the way the repository applies it to the stored row.</summary>
    private sealed class FakeFeedbackRepository : IFeedbackRepository
    {
        public FeedbackEntry? Entry { get; set; }
        public Exception? Throw { get; set; }
        public int Calls { get; private set; }
        public int Writes { get; private set; }

        public Task<FeedbackEntry?> UpdateTriageAsync(string feedbackId, Func<FeedbackEntry, FeedbackTriage?> decide)
        {
            Calls++;
            if (Throw != null) throw Throw;
            if (Entry == null || Entry.FeedbackId != feedbackId) return Task.FromResult<FeedbackEntry?>(null);

            var triage = decide(Entry);
            if (triage != null)
            {
                Entry.HandledAt = triage.HandledAt;
                Entry.HandledBy = triage.HandledBy;
                Entry.AdminNote = triage.AdminNote;
                Writes++;
            }
            return Task.FromResult<FeedbackEntry?>(Entry);
        }

        public Task<FeedbackEntry?> GetInAppFeedbackAsync(string upn) => throw new NotSupportedException();
        public Task<FeedbackEntry?> UpdateInAppFeedbackAsync(string upn, Func<FeedbackEntry?, FeedbackEntry?> decide) => throw new NotSupportedException();
        public Task<FeedbackEntry?> GetOffboardingFeedbackAsync(string historyRowKey) => throw new NotSupportedException();
        public Task SaveOffboardingFeedbackAsync(FeedbackEntry entry) => throw new NotSupportedException();
        public Task SaveGeneralFeedbackAsync(FeedbackEntry entry) => throw new NotSupportedException();
        public Task<int> CountGeneralFeedbackSinceAsync(string upn, DateTime sinceUtc) => throw new NotSupportedException();
        public Task<List<FeedbackEntry>> GetAllAsync() => throw new NotSupportedException();
    }
}

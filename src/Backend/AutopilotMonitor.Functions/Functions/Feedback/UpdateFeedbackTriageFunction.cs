using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Feedback;

/// <summary>
/// The operator's triage of one feedback entry on Reports › User Feedback: the Done mark and an internal note. The
/// entry is named by its <see cref="FeedbackEntry.FeedbackId"/>, whatever its kind.
/// </summary>
public class UpdateFeedbackTriageFunction
{
    private static readonly Regex FeedbackIdShape = new("^[0-9a-f]{12}$", RegexOptions.CultureInvariant);

    private readonly ILogger<UpdateFeedbackTriageFunction> _logger;
    private readonly IFeedbackRepository _feedbackRepo;

    public UpdateFeedbackTriageFunction(ILogger<UpdateFeedbackTriageFunction> logger, IFeedbackRepository feedbackRepo)
    {
        _logger = logger;
        _feedbackRepo = feedbackRepo;
    }

    [Function("UpdateFeedbackTriage")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "global/feedback/{feedbackId}")] HttpRequestData req,
        string feedbackId)
    {
        try
        {
            // Authentication + GlobalAdminOnly authorization enforced by PolicyEnforcementMiddleware
            var operatorUpn = TenantHelper.GetUserIdentifier(req);

            var read = await req.ReadAsync<UpdateFeedbackTriageRequest>();
            if (read.Error != null) return read.Error;

            FeedbackEntry updated;
            try
            {
                updated = await ProcessAsync(feedbackId, read.Value!, operatorUpn, DateTime.UtcNow);
            }
            catch (KeyNotFoundException ex)
            {
                return await req.NotFoundAsync(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return await req.BadRequestAsync(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return await req.ConflictAsync(ex.Message);
            }

            return await req.OkAsync(new UpdateFeedbackTriageResponse { Success = true, Feedback = FeedbackWire.ToWire(updated) });
        }
        catch (Exception ex)
        {
            return await req.InternalServerErrorAsync(_logger, ex, "UpdateFeedbackTriage");
        }
    }

    /// <summary>
    /// The triage without the HTTP shell, so tests drive every branch directly. Throws
    /// <see cref="ArgumentException"/> for an invalid request, <see cref="KeyNotFoundException"/> when no entry carries
    /// the id and <see cref="InvalidOperationException"/> when the row kept changing; returns the entry as stored.
    /// </summary>
    internal async Task<FeedbackEntry> ProcessAsync(
        string feedbackId, UpdateFeedbackTriageRequest body, string operatorUpn, DateTime nowUtc)
    {
        // The shape check also keeps the id out of the OData filter as anything but a literal.
        if (!FeedbackIdShape.IsMatch(feedbackId ?? string.Empty))
            throw new ArgumentException("feedbackId must be 12 lowercase hex characters.");
        if (body.Handled == null && body.AdminNote == null)
            throw new ArgumentException("Nothing to change: set handled or adminNote.");
        var note = body.AdminNote?.Trim();
        if (note?.Length > Constants.SubmissionLimits.FeedbackTextMaxChars)
            throw new ArgumentException(
                $"The note is longer than {Constants.SubmissionLimits.FeedbackTextMaxChars} characters.");

        var updated = await _feedbackRepo.UpdateTriageAsync(
                          feedbackId!, current => Decide(current, body.Handled, note, operatorUpn, nowUtc))
                      ?? throw new KeyNotFoundException($"Feedback {feedbackId} not found.");

        _logger.LogInformation("Feedback {FeedbackId} triaged by {Operator}: handled={Handled}, note {NoteState}",
            feedbackId, operatorUpn, updated.HandledAt != null, updated.AdminNote == null ? "none" : "set");
        return updated;
    }

    /// <summary>
    /// The entry's complete triage after the request, decided on the row as stored (again after a conflict), or null
    /// when nothing changes. Marking an entry that is already Done keeps its first stamp; <paramref name="note"/> is
    /// trimmed, null leaves the note as it is and empty removes it.
    /// </summary>
    internal static FeedbackTriage? Decide(
        FeedbackEntry current, bool? handled, string? note, string operatorUpn, DateTime nowUtc)
    {
        var (handledAt, handledBy) = handled switch
        {
            true when current.HandledAt != null => (current.HandledAt, current.HandledBy),
            true => (nowUtc, operatorUpn),
            false => ((DateTime?)null, (string?)null),
            null => (current.HandledAt, current.HandledBy),
        };
        var adminNote = note == null ? current.AdminNote : note.Length == 0 ? null : note;

        if (handledAt == current.HandledAt && handledBy == current.HandledBy && adminNote == current.AdminNote)
            return null;
        return new FeedbackTriage { HandledAt = handledAt, HandledBy = handledBy, AdminNote = adminNote };
    }
}

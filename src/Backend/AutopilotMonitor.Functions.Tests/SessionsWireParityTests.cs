using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Wire-identity proof for the Sessions function folder (anonymous-object → typed-DTO
/// migration). Each fact serializes the OLD anonymous literal exactly as it stood at the
/// call site (copied from the pre-migration code, filled with realistic sample values)
/// against the NEW DTO carrying the same values, via
/// <see cref="ApiResponseWireParityTests.AssertWireIdentical"/> — key names, key order and
/// key presence/absence (WhenWritingNull) must match ordinally. Nullable slots additionally
/// get a null case proving the key vanishes identically on both sides.
/// </summary>
public class SessionsWireParityTests
{
    private static SessionSummary SampleSummary(string sessionId) => new SessionSummary
    {
        SessionId = sessionId,
        TenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
        SerialNumber = "SN-0042",
        DeviceName = "DESKTOP-CONTOSO1",
        Manufacturer = "Fabrikam Inc.",
        Model = "Latitude 9999",
        StartedAt = new DateTime(2026, 8, 30, 11, 15, 0, DateTimeKind.Utc),
        CurrentPhase = 3,
        CurrentPhaseDetail = "Device Setup",
        Status = SessionStatus.InProgress,
        FailureReason = string.Empty,
    };

    // ---- GetSessions / GetAllSessions -----------------------------------------------------

    [Fact]
    public void SessionListResponse_matches_the_paged_listing_shape()
    {
        IReadOnlyList<SessionSummary> items = new List<SessionSummary>
        {
            SampleSummary("0b6f7a37-1111-4d61-9c93-0aa111111111"),
            SampleSummary("0b6f7a37-2222-4d61-9c93-0aa222222222"),
        };
        string? nextLink = "/api/sessions?pageSize=2&continuation=abc";

        AssertParity(
            new
            {
                success = true,
                count = items.Count,
                sessions = items,
                nextLink,
            },
            new SessionListResponse
            {
                Success = true,
                Count = items.Count,
                Sessions = items,
                NextLink = nextLink,
            });
    }

    [Fact]
    public void SessionListResponse_omits_nextLink_on_the_last_page()
    {
        IReadOnlyList<SessionSummary> items = new List<SessionSummary>();
        string? nextLink = null;

        AssertParity(
            new
            {
                success = true,
                count = items.Count,
                sessions = items,
                nextLink,
            },
            new SessionListResponse
            {
                Success = true,
                Count = items.Count,
                Sessions = items,
                NextLink = null,
            });
    }

    // ---- SearchSessions ------------------------------------------------------------------

    [Fact]
    public void SearchSessionsResponse_matches_the_unprojected_shape()
    {
        IReadOnlyList<SessionSummary> pageItems = new List<SessionSummary>
        {
            SampleSummary("3f1c9d55-aaaa-4e0e-8888-52f3aaaa0001"),
        };
        // Old site: `object sessionsPayload` — either the full items or the fields= projection.
        object sessionsPayload = pageItems;
        string? nextLink = "/api/search/sessions?pageSize=1&continuation=xyz";

        AssertParity(
            new
            {
                success = true,
                count = pageItems.Count,
                sessions = sessionsPayload,
                nextLink,
            },
            new SearchSessionsResponse
            {
                Success = true,
                Count = pageItems.Count,
                Sessions = pageItems,
                NextLink = nextLink,
            });
    }

    [Fact]
    public void SearchSessionsResponse_matches_the_fields_projected_shape_and_omits_null_nextLink()
    {
        var projected = new List<Dictionary<string, object?>>
        {
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["sessionId"] = "3f1c9d55-bbbb-4e0e-8888-52f3aaaa0002",
                ["status"] = "Failed",
                ["startedAt"] = new DateTime(2026, 8, 29, 7, 0, 0, DateTimeKind.Utc),
            },
        };
        object sessionsPayload = projected;
        string? nextLink = null;

        AssertParity(
            new
            {
                success = true,
                count = 1,
                sessions = sessionsPayload,
                nextLink,
            },
            new SearchSessionsResponse
            {
                Success = true,
                Count = 1,
                Sessions = projected,
                NextLink = null,
            });
    }

    // ---- GetSessionStats / GetAllSessionStats --------------------------------------------

    [Fact]
    public void SessionStatsResponse_matches_the_stats_shape()
    {
        var stats = new SessionStats
        {
            Days = 7,
            ActiveCount = 3,
            TotalLastNDays = 42,
            SucceededLastNDays = 30,
            FailedLastNDays = 5,
            IncompleteLastNDays = 7,
            PendingLastNDays = 2,
            StalledLastNDays = 1,
            AwaitingUserLastNDays = 1,
            OtherLastNDays = 1,
            SuccessRatePct = 86,
            AvgDurationMinutes = 55,
            MedianDurationMinutes = 48,
            P90DurationMinutes = 92,
            TotalToday = 4,
            FailedToday = 1,
            ComputedAt = new DateTime(2026, 8, 30, 12, 0, 0, DateTimeKind.Utc),
        };

        AssertParity(
            new { success = true, stats },
            new SessionStatsResponse { Success = true, Stats = stats });
    }

    // ---- GetSession ----------------------------------------------------------------------

    [Fact]
    public void GetSessionResponse_matches_the_single_session_shape()
    {
        var session = SampleSummary("9d2f5f70-cccc-4f31-9f1e-52f3aaaa0003");

        AssertParity(
            new
            {
                success = true,
                session
            },
            new GetSessionResponse
            {
                Success = true,
                Session = session
            });
    }

    // ---- GetSessionEvents (unpaginated + paginated) --------------------------------------

    [Fact]
    public void GetSessionEventsResponse_matches_the_unpaginated_shape_without_a_nextLink_key()
    {
        var sessionId = "5c8e1b20-dddd-49a2-8bd1-52f3aaaa0004";
        // EventFieldProjection.Project returns List<object> (full events or dictionary projections).
        var events = new List<object>
        {
            new EnrollmentEvent
            {
                EventId = "evt-0001",
                SessionId = sessionId,
                EventType = "phase_transition",
                Timestamp = new DateTime(2026, 8, 30, 11, 20, 0, DateTimeKind.Utc),
            },
            new Dictionary<string, object?> { ["eventType"] = "app_install_start" },
        };

        AssertParity(
            new
            {
                success = true,
                sessionId,
                count = events.Count,
                events,
            },
            new GetSessionEventsResponse
            {
                Success = true,
                SessionId = sessionId,
                Count = events.Count,
                Events = events,
                // NextLink stays null → the key is absent, exactly like the old literal
                // that never declared it.
            });
    }

    [Fact]
    public void GetSessionEventsResponse_matches_the_paginated_shape_with_a_nextLink()
    {
        var sessionId = "5c8e1b20-eeee-49a2-8bd1-52f3aaaa0005";
        var events = new List<object>();
        string? nextLink = "/api/sessions/5c8e1b20-eeee-49a2-8bd1-52f3aaaa0005/events?pageSize=100&continuation=tok";

        AssertParity(
            new
            {
                success = true,
                sessionId,
                count = events.Count,
                events,
                nextLink,
            },
            new GetSessionEventsResponse
            {
                Success = true,
                SessionId = sessionId,
                Count = events.Count,
                Events = events,
                NextLink = nextLink,
            });
    }

    [Fact]
    public void GetSessionEventsResponse_omits_a_null_nextLink_on_the_paginated_path()
    {
        var sessionId = "5c8e1b20-ffff-49a2-8bd1-52f3aaaa0006";
        var events = new List<object>();
        string? nextLink = null;

        AssertParity(
            new
            {
                success = true,
                sessionId,
                count = events.Count,
                events,
                nextLink,
            },
            new GetSessionEventsResponse
            {
                Success = true,
                SessionId = sessionId,
                Count = events.Count,
                Events = events,
                NextLink = null,
            });
    }

    // ---- GetSessionDeletionsList ---------------------------------------------------------

    [Fact]
    public void GetSessionDeletionsListResponse_matches_the_deletion_listing_shape()
    {
        var state = "Queued";
        int? strandedSinceMinutes = 30;
        var tenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
        var sessionId = "add53f44-0004-4b7c-a1d2-52f3aaaa0010";
        var deletionState = "Queued";
        var manifestId = "m-20260830-01";
        var timestamp = new DateTime(2026, 8, 30, 10, 0, 0, DateTimeKind.Utc).ToString("o");
        var ageMinutes = 65;

        var anonymousSessions = new List<object>
        {
            new
            {
                tenantId,
                sessionId,
                deletionState,
                manifestId,
                timestamp,
                ageMinutes,
            },
        };
        var typedSessions = new List<SessionDeletionListItem>
        {
            new SessionDeletionListItem
            {
                TenantId = tenantId,
                SessionId = sessionId,
                DeletionState = deletionState,
                ManifestId = manifestId,
                Timestamp = timestamp,
                AgeMinutes = ageMinutes,
            },
        };

        AssertParity(
            new
            {
                success = true,
                state,
                strandedSinceMinutes,
                count = anonymousSessions.Count,
                sessions = anonymousSessions,
            },
            new GetSessionDeletionsListResponse
            {
                Success = true,
                State = state,
                StrandedSinceMinutes = strandedSinceMinutes,
                Count = typedSessions.Count,
                Sessions = typedSessions,
            });
    }

    [Fact]
    public void GetSessionDeletionsListResponse_omits_a_null_strandedSinceMinutes()
    {
        var state = "Poisoned";
        int? strandedSinceMinutes = null;
        var sessions = new List<object>();

        AssertParity(
            new
            {
                success = true,
                state,
                strandedSinceMinutes,
                count = sessions.Count,
                sessions,
            },
            new GetSessionDeletionsListResponse
            {
                Success = true,
                State = state,
                StrandedSinceMinutes = null,
                Count = 0,
                Sessions = new List<SessionDeletionListItem>(),
            });
    }

    // ---- GetTenantDeletionManifests ------------------------------------------------------

    [Fact]
    public void GetTenantDeletionManifestsResponse_matches_the_manifest_tree_shape()
    {
        var tenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
        string? sessionFilter = "bee64055-0005-4b7c-a1d2-52f3aaaa0011";
        var manifestId = "m-20260829-02";
        long sizeBytes = 20480;
        var lastModifiedUtc = new DateTime(2026, 8, 29, 18, 30, 0, DateTimeKind.Utc).ToString("o");

        var anonymousManifests = new List<object>
        {
            new
            {
                manifestId,
                sizeBytes,
                lastModifiedUtc,
            },
        };
        var anonymousSessions = new List<object>
        {
            new
            {
                sessionId = sessionFilter,
                manifestCount = anonymousManifests.Count,
                latestManifestUtc = lastModifiedUtc,
                manifests = anonymousManifests,
            },
        };

        var typedManifests = new List<TenantDeletionManifestItem>
        {
            new TenantDeletionManifestItem
            {
                ManifestId = manifestId,
                SizeBytes = sizeBytes,
                LastModifiedUtc = lastModifiedUtc,
            },
        };
        var typedSessions = new List<TenantDeletionManifestSessionNode>
        {
            new TenantDeletionManifestSessionNode
            {
                SessionId = sessionFilter!,
                ManifestCount = typedManifests.Count,
                LatestManifestUtc = lastModifiedUtc,
                Manifests = typedManifests,
            },
        };

        AssertParity(
            new
            {
                success = true,
                tenantId,
                sessionFilter,
                sessionCount = anonymousSessions.Count,
                manifestCount = 1,
                sessions = anonymousSessions,
            },
            new GetTenantDeletionManifestsResponse
            {
                Success = true,
                TenantId = tenantId,
                SessionFilter = sessionFilter,
                SessionCount = typedSessions.Count,
                ManifestCount = 1,
                Sessions = typedSessions,
            });
    }

    [Fact]
    public void GetTenantDeletionManifestsResponse_omits_a_null_sessionFilter()
    {
        var tenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d";
        string? sessionFilter = null;
        var sessions = new List<object>();

        AssertParity(
            new
            {
                success = true,
                tenantId,
                sessionFilter,
                sessionCount = sessions.Count,
                manifestCount = 0,
                sessions,
            },
            new GetTenantDeletionManifestsResponse
            {
                Success = true,
                TenantId = tenantId,
                SessionFilter = null,
                SessionCount = 0,
                ManifestCount = 0,
                Sessions = new List<TenantDeletionManifestSessionNode>(),
            });
    }

    // ---- GetTenantsWithDeletionManifests -------------------------------------------------

    [Fact]
    public void GetTenantsWithDeletionManifestsResponse_matches_the_tenant_id_listing_shape()
    {
        var sorted = new List<string>
        {
            "0a0a35a2-30b2-4f2f-9a1b-6d9f1a2b3c01",
            "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
        };

        AssertParity(
            new
            {
                success = true,
                count = sorted.Count,
                tenantIds = sorted,
            },
            new GetTenantsWithDeletionManifestsResponse
            {
                Success = true,
                Count = sorted.Count,
                TenantIds = sorted,
            });
    }

    // ---- QuickSearchSessions -------------------------------------------------------------

    [Fact]
    public void QuickSearchSessionsResponse_matches_the_typeahead_shape()
    {
        var results = new List<QuickSearchResult>
        {
            new QuickSearchResult
            {
                SessionId = "cff75166-0006-4b7c-a1d2-52f3aaaa0012",
                SerialNumber = "SN-0042",
                DeviceName = "DESKTOP-CONTOSO1",
                Status = SessionStatus.Succeeded,
                StartedAt = new DateTime(2026, 8, 30, 9, 0, 0, DateTimeKind.Utc),
                MatchedField = "serialNumber",
            },
        };

        AssertParity(
            new
            {
                success = true,
                count = results.Count,
                results
            },
            new QuickSearchSessionsResponse
            {
                Success = true,
                Count = results.Count,
                Results = results
            });
    }

    // ---- GetSessionDeletePreview (mode=summary) ------------------------------------------

    [Fact]
    public void GetSessionDeletePreviewResponse_matches_the_summary_shape()
    {
        string? inFlightHint = "Cascade in progress (state=Running, manifestId=m-1); preview shows current data anyway.";
        var preflightCounts = new Dictionary<string, int> { ["Sessions"] = 1, ["Events"] = 250 };
        var anonymousSampleKeys = new Dictionary<string, List<object>>(StringComparer.Ordinal)
        {
            ["Events"] = new List<object> { new { pk = "tenant_session", rk = "0000000000000000001" } },
        };
        var typedSampleKeys = new Dictionary<string, List<DeletionRowKeySample>>(StringComparer.Ordinal)
        {
            ["Events"] = new List<DeletionRowKeySample>
            {
                new DeletionRowKeySample { Pk = "tenant_session", Rk = "0000000000000000001" },
            },
        };
        long totalRowCount = 251;
        long estimatedBytes = 40960;
        long builderDurationMs = 320;
        var schemaHash = "sha256:abcd";
        var manifestId = "m-20260830-03";

        AssertParity(
            new
            {
                success = true,
                mode = "summary",
                inFlightHint,
                preflightCounts,
                sampleKeys = anonymousSampleKeys,
                estimatedRowCount = totalRowCount,
                estimatedSnapshotBytes = estimatedBytes,
                builderDurationMs,
                schemaHash,
                manifestId,
            },
            new GetSessionDeletePreviewResponse
            {
                Success = true,
                Mode = "summary",
                InFlightHint = inFlightHint,
                PreflightCounts = preflightCounts,
                SampleKeys = typedSampleKeys,
                EstimatedRowCount = totalRowCount,
                EstimatedSnapshotBytes = estimatedBytes,
                BuilderDurationMs = builderDurationMs,
                SchemaHash = schemaHash,
                ManifestId = manifestId,
            });
    }

    [Fact]
    public void GetSessionDeletePreviewResponse_omits_a_null_inFlightHint()
    {
        string? inFlightHint = null;
        var preflightCounts = new Dictionary<string, int>();
        var sampleKeys = new Dictionary<string, List<object>>(StringComparer.Ordinal);

        AssertParity(
            new
            {
                success = true,
                mode = "summary",
                inFlightHint,
                preflightCounts,
                sampleKeys,
                estimatedRowCount = 0L,
                estimatedSnapshotBytes = -1L,
                builderDurationMs = 12L,
                schemaHash = "sha256:abcd",
                manifestId = "m-20260830-04",
            },
            new GetSessionDeletePreviewResponse
            {
                Success = true,
                Mode = "summary",
                InFlightHint = null,
                PreflightCounts = preflightCounts,
                SampleKeys = new Dictionary<string, List<DeletionRowKeySample>>(StringComparer.Ordinal),
                EstimatedRowCount = 0,
                EstimatedSnapshotBytes = -1,
                BuilderDurationMs = 12,
                SchemaHash = "sha256:abcd",
                ManifestId = "m-20260830-04",
            });
    }

    // ---- GetSessionDeletionManifest (mode=summary) ---------------------------------------

    [Fact]
    public void GetSessionDeletionManifestResponse_matches_the_stored_summary_shape_with_progress()
    {
        var manifestId = "m-20260830-05";
        var schemaHash = "sha256:ef01";
        var snapshotSha = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
        var preflightCounts = new Dictionary<string, int> { ["Sessions"] = 1 };
        var anonymousSampleKeys = new Dictionary<string, List<object>>(StringComparer.Ordinal)
        {
            ["Sessions"] = new List<object> { new { pk = "6a6a35a2", rk = "sess-1" } },
        };
        var typedSampleKeys = new Dictionary<string, List<DeletionRowKeySample>>(StringComparer.Ordinal)
        {
            ["Sessions"] = new List<DeletionRowKeySample> { new DeletionRowKeySample { Pk = "6a6a35a2", Rk = "sess-1" } },
        };
        var completedSteps = new HashSet<int> { 0, 1, 2 };
        DateTime? completedAt = new DateTime(2026, 8, 30, 12, 5, 0, DateTimeKind.Utc);

        AssertParity(
            new
            {
                success = true,
                mode = "summary",
                source = "stored",
                manifestId,
                schemaHash,
                snapshotSha256 = snapshotSha,
                estimatedRowCount = 1L,
                estimatedSnapshotBytes = 2048L,
                preflightCounts,
                sampleKeys = anonymousSampleKeys,
                progress = new
                {
                    SnapshotSha256 = snapshotSha,
                    completedStepOrders = completedSteps,
                    VerificationDone = true,
                    TombstoneStarted = true,
                    CompletedAt = completedAt,
                    aggregateDecrementsApplied = 2,
                    restoreReIncrementsApplied = 0,
                    LastFailureType = (string?)"ResidualRows",
                    LastFailureMessage = (string?)"3 residual rows observed",
                    LastObservedResidualCount = (int?)3,
                    LastResidualSampleJson = (string?)"[{\"pk\":\"a\",\"rk\":\"b\"}]",
                },
            },
            new GetSessionDeletionManifestResponse
            {
                Success = true,
                Mode = "summary",
                Source = "stored",
                ManifestId = manifestId,
                SchemaHash = schemaHash,
                SnapshotSha256 = snapshotSha,
                EstimatedRowCount = 1,
                EstimatedSnapshotBytes = 2048,
                PreflightCounts = preflightCounts,
                SampleKeys = typedSampleKeys,
                Progress = new SessionDeletionProgressWire
                {
                    SnapshotSha256 = snapshotSha,
                    CompletedStepOrders = completedSteps,
                    VerificationDone = true,
                    TombstoneStarted = true,
                    CompletedAt = completedAt,
                    AggregateDecrementsApplied = 2,
                    RestoreReIncrementsApplied = 0,
                    LastFailureType = "ResidualRows",
                    LastFailureMessage = "3 residual rows observed",
                    LastObservedResidualCount = 3,
                    LastResidualSampleJson = "[{\"pk\":\"a\",\"rk\":\"b\"}]",
                },
            });
    }

    [Fact]
    public void GetSessionDeletionManifestResponse_omits_null_slots_inside_progress()
    {
        var snapshotSha = "aa86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
        var completedSteps = new HashSet<int> { 0 };

        AssertParity(
            new
            {
                success = true,
                mode = "summary",
                source = "stored",
                manifestId = "m-20260830-06",
                schemaHash = "sha256:ef02",
                snapshotSha256 = snapshotSha,
                estimatedRowCount = 0L,
                estimatedSnapshotBytes = 512L,
                preflightCounts = new Dictionary<string, int>(),
                sampleKeys = new Dictionary<string, List<object>>(StringComparer.Ordinal),
                progress = new
                {
                    SnapshotSha256 = snapshotSha,
                    completedStepOrders = completedSteps,
                    VerificationDone = false,
                    TombstoneStarted = false,
                    CompletedAt = (DateTime?)null,
                    aggregateDecrementsApplied = 0,
                    restoreReIncrementsApplied = 0,
                    LastFailureType = (string?)null,
                    LastFailureMessage = (string?)null,
                    LastObservedResidualCount = (int?)null,
                    LastResidualSampleJson = (string?)null,
                },
            },
            new GetSessionDeletionManifestResponse
            {
                Success = true,
                Mode = "summary",
                Source = "stored",
                ManifestId = "m-20260830-06",
                SchemaHash = "sha256:ef02",
                SnapshotSha256 = snapshotSha,
                EstimatedRowCount = 0,
                EstimatedSnapshotBytes = 512,
                PreflightCounts = new Dictionary<string, int>(),
                SampleKeys = new Dictionary<string, List<DeletionRowKeySample>>(StringComparer.Ordinal),
                Progress = new SessionDeletionProgressWire
                {
                    SnapshotSha256 = snapshotSha,
                    CompletedStepOrders = completedSteps,
                    VerificationDone = false,
                    TombstoneStarted = false,
                    CompletedAt = null,
                    AggregateDecrementsApplied = 0,
                    RestoreReIncrementsApplied = 0,
                    LastFailureType = null,
                    LastFailureMessage = null,
                    LastObservedResidualCount = null,
                    LastResidualSampleJson = null,
                },
            });
    }

    [Fact]
    public void GetSessionDeletionManifestResponse_omits_a_null_progress_object()
    {
        var snapshotSha = "bb86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
        // Old site: `progress = progress == null ? null : new { ... }` — the whole key vanishes.
        object? progress = null;

        AssertParity(
            new
            {
                success = true,
                mode = "summary",
                source = "stored",
                manifestId = "m-20260830-07",
                schemaHash = "sha256:ef03",
                snapshotSha256 = snapshotSha,
                estimatedRowCount = 0L,
                estimatedSnapshotBytes = 256L,
                preflightCounts = new Dictionary<string, int>(),
                sampleKeys = new Dictionary<string, List<object>>(StringComparer.Ordinal),
                progress,
            },
            new GetSessionDeletionManifestResponse
            {
                Success = true,
                Mode = "summary",
                Source = "stored",
                ManifestId = "m-20260830-07",
                SchemaHash = "sha256:ef03",
                SnapshotSha256 = snapshotSha,
                EstimatedRowCount = 0,
                EstimatedSnapshotBytes = 256,
                PreflightCounts = new Dictionary<string, int>(),
                SampleKeys = new Dictionary<string, List<DeletionRowKeySample>>(StringComparer.Ordinal),
                Progress = null,
            });
    }

    // ---- MarkSessionFailed / MarkSessionSucceeded ----------------------------------------

    [Fact]
    public void MarkSessionFailed_success_body_matches_SuccessMessageResponse()
    {
        var sessionId = "dee86277-0007-4b7c-a1d2-52f3aaaa0013";

        AssertParity(
            new
            {
                success = true,
                message = $"Session {sessionId} marked as failed"
            },
            new SuccessMessageResponse
            {
                Success = true,
                Message = $"Session {sessionId} marked as failed"
            });
    }

    [Fact]
    public void MarkSessionSucceeded_success_body_matches_SuccessMessageResponse()
    {
        var sessionId = "eff97388-0008-4b7c-a1d2-52f3aaaa0014";

        AssertParity(
            new
            {
                success = true,
                message = $"Session {sessionId} marked as succeeded"
            },
            new SuccessMessageResponse
            {
                Success = true,
                Message = $"Session {sessionId} marked as succeeded"
            });
    }

    // ---- QueueSessionAction --------------------------------------------------------------

    [Fact]
    public void QueueSessionActionResponse_matches_the_queue_acknowledgement_shape()
    {
        var actionType = "request_diagnostics";
        var queuedAt = new DateTime(2026, 8, 30, 13, 37, 0, DateTimeKind.Utc);

        AssertParity(
            new
            {
                success = true,
                message = $"Action '{actionType}' queued for delivery",
                queuedAt
            },
            new QueueSessionActionResponse
            {
                Success = true,
                Message = $"Action '{actionType}' queued for delivery",
                QueuedAt = queuedAt
            });
    }

    // ---- GetSessionDiagnosis (new endpoint, shape pinned) --------------------------------

    [Fact]
    public void GetSessionDiagnosisResponse_pins_the_full_headline_shape()
    {
        var at = new DateTime(2026, 10, 13, 14, 44, 24, DateTimeKind.Utc);
        var failedAt = new DateTime(2026, 10, 13, 14, 19, 46, DateTimeKind.Utc);
        var startedAt = new DateTime(2026, 10, 13, 14, 16, 0, DateTimeKind.Utc);

        AssertParity(
            new
            {
                success = true,
                sessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                headline = new
                {
                    outcome = "failed",
                    cause = "esp_app_failure",
                    verdictPath = "agent:failed",
                    reasonText = "enrollment_failed: esp_terminal_failure (0x80d03805)",
                    at,
                    ruleId = "ANALYZE-APP-013",
                    supersededBySessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                    failedStep = new
                    {
                        category = "AccountSetup",
                        subcategory = "Apps",
                        errorCode = "0x80d03805",
                        failureType = "Provisioning_AccountSetup_Apps_Failed",
                        reason = "esp_terminal_failure",
                        at,
                        eventId = "evt-9",
                    },
                    culprits = new[]
                    {
                        new
                        {
                            kind = "app",
                            evidence = "install_failed",
                            key = "00000000-0000-4000-8000-0000000000a1",
                            name = "Contoso Notes",
                            appType = "WinGet",
                            intent = "Install",
                            targeted = "User",
                            state = "Error",
                            errorCode = "0x80d03805",
                            exitCode = "1",
                            postInstallDetection = "NotDetected",
                            installStarts = 4,
                            lastStartedAt = startedAt,
                            failedAt,
                            espBlocking = true,
                            progressPercent = 40,
                            confidence = "high",
                            scope = "device",
                            stalledForMinutes = 15.5,
                            eventId = "evt-7",
                        },
                    },
                    esp = new[]
                    {
                        new
                        {
                            category = "AccountSetup",
                            state = "failed",
                            subcategories = new[] { new { name = "Apps", state = "failed", statusText = "Failed", errorCode = "0x80d03805" } },
                        },
                    },
                    espConfig = new
                    {
                        continueAnyway = false,
                        tryAgain = true,
                        reset = false,
                        timeoutMinutes = 40,
                        skipUserEsp = false,
                        skipDeviceEsp = false,
                        blockingAppCount = 3,
                    },
                    waiting = new[] { new { kind = "app", name = "Contoso VPN", state = "installing" } },
                    caveats = new[] { "agent_started_late" },
                },
            },
            new GetSessionDiagnosisResponse
            {
                Success = true,
                SessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                Headline = new DiagnosisHeadline
                {
                    Outcome = DiagnosisOutcomes.Failed,
                    Cause = DiagnosisCauses.EspAppFailure,
                    VerdictPath = VerdictPaths.AgentFailed,
                    ReasonText = "enrollment_failed: esp_terminal_failure (0x80d03805)",
                    At = at,
                    RuleId = "ANALYZE-APP-013",
                    SupersededBySessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                    FailedStep = new DiagnosisFailedStep
                    {
                        Category = "AccountSetup",
                        Subcategory = "Apps",
                        ErrorCode = "0x80d03805",
                        FailureType = "Provisioning_AccountSetup_Apps_Failed",
                        Reason = "esp_terminal_failure",
                        At = at,
                        EventId = "evt-9",
                    },
                    Culprits = new List<DiagnosisCulprit>
                    {
                        new DiagnosisCulprit
                        {
                            Kind = DiagnosisCulpritKinds.App,
                            Evidence = DiagnosisCulpritEvidence.InstallFailed,
                            Key = "00000000-0000-4000-8000-0000000000a1",
                            Name = "Contoso Notes",
                            AppType = "WinGet",
                            Intent = "Install",
                            Targeted = "User",
                            State = "Error",
                            ErrorCode = "0x80d03805",
                            ExitCode = "1",
                            PostInstallDetection = "NotDetected",
                            InstallStarts = 4,
                            LastStartedAt = startedAt,
                            FailedAt = failedAt,
                            EspBlocking = true,
                            ProgressPercent = 40,
                            Confidence = "high",
                            Scope = "device",
                            StalledForMinutes = 15.5,
                            EventId = "evt-7",
                        },
                    },
                    Esp = new List<DiagnosisEspCategory>
                    {
                        new DiagnosisEspCategory
                        {
                            Category = "AccountSetup",
                            State = "failed",
                            Subcategories = new List<DiagnosisEspSubcategory>
                            {
                                new DiagnosisEspSubcategory { Name = "Apps", State = "failed", StatusText = "Failed", ErrorCode = "0x80d03805" },
                            },
                        },
                    },
                    EspConfig = new DiagnosisEspConfig
                    {
                        ContinueAnyway = false,
                        TryAgain = true,
                        Reset = false,
                        TimeoutMinutes = 40,
                        SkipUserEsp = false,
                        SkipDeviceEsp = false,
                        BlockingAppCount = 3,
                    },
                    Waiting = new List<DiagnosisWaitItem> { new DiagnosisWaitItem { Kind = DiagnosisWaitKinds.App, Name = "Contoso VPN", State = "installing" } },
                    Caveats = new List<string> { DiagnosisCaveats.AgentStartedLate },
                },
            });
    }

    [Fact]
    public void GetSessionDiagnosisResponse_drops_every_empty_slot()
    {
        AssertParity(
            new
            {
                success = true,
                sessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                headline = new { outcome = "in_progress", cause = "none", verdictPath = "register:new" },
            },
            new GetSessionDiagnosisResponse
            {
                Success = true,
                SessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                Headline = new DiagnosisHeadline
                {
                    Outcome = DiagnosisOutcomes.InProgress,
                    Cause = DiagnosisCauses.None,
                    VerdictPath = VerdictPaths.RegisterNew,
                },
            });
    }

    // ---- CopySession (POST global/sessions/{sessionId}/copy) -----------------------------------

    [Fact]
    public void SessionCopyResponse_pins_the_dry_run_report_shape()
    {
        var rows = new Dictionary<string, int> { ["Events"] = 412, ["Sessions"] = 1, ["SessionAnnotations"] = 2 };
        var sessionRow = new Dictionary<string, string> { ["DeviceName"] = "DESKTOP-K2V9XQ4", ["Status"] = "Succeeded" };
        var samples = new Dictionary<string, string> { ["app_install_failed"] = "Company Portal failed with 0x87D1041C" };
        var omitted = new Dictionary<string, int> { ["appNames"] = 12 };
        AssertParity(
            new
            {
                outcome = "planned",
                message = "Dry run: nothing was written.",
                planToken = "v1.0b6f7a37-1111-4d61-9c93-0aa111111111." + new string('a', 64),
                newSessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                sourceTenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                sourceSessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                targetTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e",
                targetDomain = "tatooine.example",
                scrub = true,
                timeShiftDays = 14,
                timeChanges = new[] { new { column = "StartedAt", from = "2026-11-02T08:00:00.0000000Z", to = "2026-11-16T08:00:00.0000000Z" } },
                rowsByTable = rows,
                inventoryCounters = 37,
                replacements = new[] { new { from = "jdoe@contoso.com", to = "leia.organa@tatooine.example", kind = "upn" } },
                unresolved = new[] { new { kind = "domain", value = "contoso.onmicrosoft.com" } },
                leaks = new[]
                {
                    new
                    {
                        table = "Events", partitionKey = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e_0b6f7a37-1111-4d61-9c93-0aa111111111",
                        rowKey = "20261116080000123_0000000042", column = "Message", value = "jdoe", context = "Saved jdoePhoto.png",
                    },
                },
                blockers = new[] { "The session has rows in table FutureTable, which the copy does not know yet." },
                freeStrings = new
                {
                    eventSources = new[] { "Agent", "IME" },
                    appNames = new[] { "Company Portal" },
                    softwareNames = new[] { "Microsoft Edge" },
                    failureReason = "App installation failed",
                    sampleMessages = samples,
                    sourceNotes = new[] { "operator: [root_cause_confirmed] Proxy blocked the ESP" },
                },
                sessionRow,
                omitted,
                durationMs = 840L,
            },
            new SessionCopyResponse
            {
                Outcome = SessionCopyOutcomes.Planned,
                Message = "Dry run: nothing was written.",
                PlanToken = "v1.0b6f7a37-1111-4d61-9c93-0aa111111111." + new string('a', 64),
                NewSessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                SourceTenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                SourceSessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                TargetTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e",
                TargetDomain = "tatooine.example",
                Scrub = true,
                TimeShiftDays = 14,
                TimeChanges = new() { new SessionCopyTimeChange { Column = "StartedAt", From = "2026-11-02T08:00:00.0000000Z", To = "2026-11-16T08:00:00.0000000Z" } },
                RowsByTable = rows,
                InventoryCounters = 37,
                Replacements = new() { new SessionCopyReplacement { From = "jdoe@contoso.com", To = "leia.organa@tatooine.example", Kind = SessionCopyReplacementKinds.Upn } },
                Unresolved = new() { new SessionCopyFinding { Kind = SessionCopyReplacementKinds.Domain, Value = "contoso.onmicrosoft.com" } },
                Leaks = new()
                {
                    new SessionCopyLeak
                    {
                        Table = "Events", PartitionKey = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e_0b6f7a37-1111-4d61-9c93-0aa111111111",
                        RowKey = "20261116080000123_0000000042", Column = "Message", Value = "jdoe", Context = "Saved jdoePhoto.png",
                    },
                },
                Blockers = new() { "The session has rows in table FutureTable, which the copy does not know yet." },
                FreeStrings = new SessionCopyFreeStrings
                {
                    EventSources = new() { "Agent", "IME" },
                    AppNames = new() { "Company Portal" },
                    SoftwareNames = new() { "Microsoft Edge" },
                    FailureReason = "App installation failed",
                    SampleMessages = samples,
                    SourceNotes = new() { "operator: [root_cause_confirmed] Proxy blocked the ESP" },
                },
                SessionRow = sessionRow,
                Omitted = omitted,
                DurationMs = 840,
            });
    }

    [Fact]
    public void SessionCopyResponse_pins_the_copy_with_its_read_back_and_drops_the_report_when_already_copied()
    {
        var found = new Dictionary<string, int> { ["Events"] = 412, ["Sessions"] = 1 };
        AssertParity(
            new
            {
                outcome = "copied",
                message = "Copied as session 0b6f7a37-1111-4d61-9c93-0aa111111111.",
                newSessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                sourceTenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                sourceSessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                targetTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e",
                scrub = false,
                timeShiftDays = 0,
                inventoryCounters = 0,
                verification = new { ok = false, rowsByTable = found, problems = new[] { "SessionsIndex: 0 of 1 rows found" } },
                durationMs = 2100L,
            },
            new SessionCopyResponse
            {
                Outcome = SessionCopyOutcomes.Copied,
                Message = "Copied as session 0b6f7a37-1111-4d61-9c93-0aa111111111.",
                NewSessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                SourceTenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                SourceSessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                TargetTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e",
                Verification = new SessionCopyVerification { Ok = false, RowsByTable = found, Problems = new() { "SessionsIndex: 0 of 1 rows found" } },
                DurationMs = 2100,
            });
        AssertParity(
            new
            {
                outcome = "alreadyCopied",
                message = "This plan token was copied already.",
                newSessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                sourceTenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                sourceSessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                targetTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e",
                targetDomain = "tatooine.example",
                scrub = true,
                timeShiftDays = 0,
                inventoryCounters = 0,
                durationMs = 12L,
            },
            new SessionCopyResponse
            {
                Outcome = SessionCopyOutcomes.AlreadyCopied,
                Message = "This plan token was copied already.",
                NewSessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                SourceTenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                SourceSessionId = "0b6f7a37-2222-4d61-9c93-0aa222222222",
                TargetTenantId = "7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e",
                TargetDomain = "tatooine.example",
                Scrub = true,
                DurationMs = 12,
            });
    }

    // ---- SessionExportTicket (POST global/sessions/{sessionId}/export-ticket) ------------------

    [Fact]
    public void SessionExportTicketResponse_pins_the_ticket_shape()
    {
        var expiresAt = new DateTime(2026, 12, 19, 12, 40, 0, DateTimeKind.Utc);
        AssertParity(
            new
            {
                success = true,
                url = "/api/global/session-exports/download?t=dGVzdC10aWNrZXQ%3D",
                expiresAt,
                tenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                sessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                fileName = "session-export_0b6f7a37-1111-4d61-9c93-0aa111111111.json.gz",
            },
            new SessionExportTicketResponse
            {
                Success = true,
                Url = "/api/global/session-exports/download?t=dGVzdC10aWNrZXQ%3D",
                ExpiresAt = expiresAt,
                TenantId = "6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d",
                SessionId = "0b6f7a37-1111-4d61-9c93-0aa111111111",
                FileName = "session-export_0b6f7a37-1111-4d61-9c93-0aa111111111.json.gz",
            });
    }

    private static void AssertParity(object anonymousLiteral, IApiResponse typed)
        => ApiResponseWireParityTests.AssertWireIdentical(anonymousLiteral, typed);
}

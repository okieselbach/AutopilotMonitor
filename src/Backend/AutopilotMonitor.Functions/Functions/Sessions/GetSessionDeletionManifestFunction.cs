using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Deletion;
using AutopilotMonitor.Shared;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions
{
    /// <summary>
    /// <c>GET /api/global/sessions/{sessionId}/deletion-manifest?tenantId=&amp;manifestId=&amp;mode=...</c> —
    /// reads the persisted cascade-delete snapshot + progress for an in-flight / poisoned cascade.
    /// Distinct from <see cref="GetSessionDeletePreviewFunction"/>, which builds a fresh dry-run
    /// manifest from current data: for a running cascade that view is misleading because the live
    /// data is already partially deleted. The Session Cleanup admin page uses THIS endpoint to
    /// show the operator the actual snapshot the worker captured at cascade start.
    /// <para>
    /// GA-only enforcement comes from <c>EndpointAccessPolicyCatalog</c>. Cross-tenant access is
    /// the design intent — the caller passes the row's <c>tenantId</c> from the listing endpoint;
    /// no <c>SessionsIndex</c> fallback because the index row is often the first thing the cascade
    /// deletes, so we cannot rely on it for a Running/Poisoned manifest.
    /// </para>
    /// </summary>
    public class GetSessionDeletionManifestFunction
    {
        private readonly ILogger<GetSessionDeletionManifestFunction> _logger;
        private readonly BlobStorageService _blob;

        public GetSessionDeletionManifestFunction(
            ILogger<GetSessionDeletionManifestFunction> logger,
            BlobStorageService blob)
        {
            _logger = logger;
            _blob = blob;
        }

        [Function("GetSessionDeletionManifest")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "global/sessions/{sessionId}/deletion-manifest")]
            HttpRequestData req,
            string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return await BadRequest(req, "sessionId is required");
            }

            var query = req.Query;
            var tenantId = query["tenantId"];
            var manifestId = query["manifestId"];
            var mode = (query["mode"] ?? "summary").ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(tenantId) || !Guid.TryParse(tenantId, out _))
            {
                return await BadRequest(req, "Query parameter 'tenantId' must be a GUID.");
            }
            if (string.IsNullOrWhiteSpace(manifestId))
            {
                return await BadRequest(req, "Query parameter 'manifestId' is required.");
            }
            if (mode != "summary" && mode != "full" && mode != "download")
            {
                return await BadRequest(req, "mode must be one of: summary, full, download");
            }

            var ct = req.FunctionContext.CancellationToken;
            DeletionManifestSnapshot snapshot;
            try
            {
                snapshot = await _blob.OpenDeletionManifestAsync(tenantId!, sessionId, manifestId!, ct);
            }
            catch (Azure.RequestFailedException rfe) when (rfe.Status == 404)
            {
                return await req.NotFoundAsync($"Manifest blob not found for tenant={tenantId} session={sessionId} manifestId={manifestId}.");
            }
            catch (InvalidDataException ex)
            {
                _logger.LogError(ex,
                    "GetSessionDeletionManifest: snapshot integrity failure for tenant={TenantId} session={SessionId} manifestId={ManifestId}",
                    tenantId, sessionId, manifestId);
                return await req.ErrorAsync(HttpStatusCode.Conflict, Constants.ApiErrorCodes.Conflict, "Snapshot SHA-256 mismatch — the manifest blob has been tampered with or the producer crashed.");
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, "GetSessionDeletionManifest");
            }

            // Progress blob — best-effort. A Preparing-phase manifest may exist without a progress
            // blob (the producer hasn't reached the upload step yet); surface as null and let the
            // UI render "no progress yet" instead of failing the whole request.
            DeletionProgress? progress = null;
            try
            {
                var (p, _) = await _blob.DownloadDeletionProgressAsync(tenantId!, sessionId, manifestId!, ct);
                progress = p;
            }
            catch (Azure.RequestFailedException rfe) when (rfe.Status == 404)
            {
                _logger.LogInformation(
                    "GetSessionDeletionManifest: no progress blob yet (likely Preparing phase) for tenant={TenantId} session={SessionId} manifestId={ManifestId}",
                    tenantId, sessionId, manifestId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "GetSessionDeletionManifest: failed to read progress blob — returning manifest only. tenant={TenantId} session={SessionId} manifestId={ManifestId}",
                    tenantId, sessionId, manifestId);
            }

            return mode switch
            {
                "full"     => await BuildFullResponse(req, snapshot, progress, ct),
                "download" => await BuildDownloadResponse(req, snapshot, ct),
                _          => await BuildSummaryResponse(req, snapshot.Outline, progress),
            };
        }

        private static async Task<HttpResponseData> BadRequest(HttpRequestData req, string message)
        {
            return await req.BadRequestAsync(message);
        }

        private static async Task<HttpResponseData> BuildSummaryResponse(
            HttpRequestData req, DeletionManifestOutline outline, DeletionProgress? progress)
        {
            var manifest = outline.Manifest;
            var response = req.CreateResponse(HttpStatusCode.OK);
            await response.WriteAsJsonAsync(new GetSessionDeletionManifestResponse
            {
                Success = true,
                Mode = "summary",
                Source = "stored",
                ManifestId = manifest.ManifestId,
                SchemaHash = manifest.SchemaHash,
                SnapshotSha256 = outline.JsonSha256Hex,
                EstimatedRowCount = manifest.Steps.Sum(s => (long)s.RowCount),
                EstimatedSnapshotBytes = outline.JsonBytes,
                PreflightCounts = manifest.PreflightCounts,
                SampleKeys = outline.SampleKeys,
                Progress = progress == null ? null : new SessionDeletionProgressWire
                {
                    SnapshotSha256 = progress.SnapshotSha256,
                    CompletedStepOrders = progress.CompletedSteps,
                    VerificationDone = progress.VerificationDone,
                    TombstoneStarted = progress.TombstoneStarted,
                    CompletedAt = progress.CompletedAt,
                    AggregateDecrementsApplied = progress.AggregateDecrementsApplied?.Count ?? 0,
                    RestoreReIncrementsApplied = progress.RestoreReIncrementsApplied?.Count ?? 0,
                    LastFailureType = progress.LastFailureType,
                    LastFailureMessage = progress.LastFailureMessage,
                    // Codex F2 round-3: this is the verifier's OBSERVED count, capped at the
                    // sample size — UI surfaces it as a lower bound when it equals the cap.
                    LastObservedResidualCount = progress.LastObservedResidualCount,
                    LastResidualSampleJson = progress.LastResidualSampleJson,
                },
            });
            return response;
        }

        // The stored JSON goes to the caller as it is read; only the progress is an object here.
        private async Task<HttpResponseData> BuildFullResponse(
            HttpRequestData req, DeletionManifestSnapshot snapshot, DeletionProgress? progress, CancellationToken ct)
        {
            await using var manifestJson = await _blob.OpenDeletionManifestJsonAsync(snapshot, ct);

            var response = req.CreateResponse(HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json");
            response.Headers.Add("X-Deletion-Manifest-Source", "stored");
            response.Headers.Add("X-Deletion-Manifest-Snapshot-Sha256", snapshot.Sha256Hex);
            response.Headers.Add("X-Deletion-Manifest-Has-Progress", (progress != null).ToString());

            await response.Body.WriteAsync("{\"manifest\":"u8.ToArray(), ct);
            await manifestJson.CopyToAsync(response.Body, ct);
            if (progress != null)
            {
                await response.Body.WriteAsync(",\"progress\":"u8.ToArray(), ct);
                await JsonSerializer.SerializeAsync(response.Body, progress, DeletionManifestJson.SerializerOptions, ct);
            }
            await response.Body.WriteAsync(Encoding.UTF8.GetBytes($",\"snapshotSha256\":\"{snapshot.Sha256Hex}\"}}"), ct);
            return response;
        }

        private async Task<HttpResponseData> BuildDownloadResponse(
            HttpRequestData req, DeletionManifestSnapshot snapshot, CancellationToken ct)
        {
            await using var gzipped = await _blob.OpenDeletionManifestGzipAsync(snapshot, ct);
            var manifest = snapshot.Manifest;
            var response = req.GzipAttachment($"{manifest.TenantId}_{manifest.SessionId}_{manifest.ManifestId}.snapshot.json.gz");
            await gzipped.CopyToAsync(response.Body, ct);
            return response;
        }
    }
}

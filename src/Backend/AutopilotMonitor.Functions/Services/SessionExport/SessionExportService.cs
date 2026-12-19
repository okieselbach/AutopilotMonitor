using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Deletion;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Functions.Services.Tables;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models.Deletion;

namespace AutopilotMonitor.Functions.Services.SessionExport
{
    /// <summary>
    /// The file a session export downloads: every stored row of one session, with the type of every column, so a local
    /// emulator can hold the same session. Operator tooling reads <see cref="Format"/> and <see cref="Version"/> before
    /// anything else; a change to the shape raises the version.
    /// </summary>
    public sealed class SessionExportDocument
    {
        public const string FormatName = "autopilot-monitor-session-export";
        public const int CurrentVersion = 1;

        public string Format { get; set; } = FormatName;
        public int Version { get; set; } = CurrentVersion;
        public DateTime ExportedAt { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string? TenantDomainName { get; set; }

        /// <summary>Every row the session's deletion would remove, step by step, with column types.</summary>
        public DeletionManifest Manifest { get; set; } = new DeletionManifest();

        /// <summary>
        /// The tenant's SoftwareInventory rows behind the session's software keys (the AGGREGATE step of
        /// <see cref="Manifest"/>): the deletion only lowers their counters, so the manifest carries the keys alone.
        /// </summary>
        public List<DeletionRowDump> SoftwareInventory { get; set; } = new List<DeletionRowDump>();
    }

    /// <summary>The export of a session, or why there is none.</summary>
    public readonly record struct SessionExportBuild(SessionExportDocument? Document, bool BeingDeleted);

    /// <summary>
    /// Builds the export of one session, read only, from the manifest builder the deletion and the copy use: a table a
    /// session starts to write reaches the export together with its deletion step, without a list of its own here.
    /// </summary>
    public class SessionExportService
    {
        /// <summary>Audit action of a minted export ticket, written in the global partition.</summary>
        public const string AuditAction = "session_exported";

        internal const string ManifestActor = "session-export";

        private readonly DeletionManifestBuilder _manifests;
        private readonly ISessionCopyStore _store;
        private readonly IConfigRepository _configs;
        private readonly Func<DateTime> _clock;

        public SessionExportService(DeletionManifestBuilder manifests, ISessionCopyStore store, IConfigRepository configs)
            : this(manifests, store, configs, () => DateTime.UtcNow)
        {
        }

        /// <summary>Test seam: injectable clock.</summary>
        internal SessionExportService(DeletionManifestBuilder manifests, ISessionCopyStore store, IConfigRepository configs, Func<DateTime> clock)
        {
            _manifests = manifests;
            _store = store;
            _configs = configs;
            _clock = clock;
        }

        /// <summary>
        /// The export of <paramref name="sessionId"/> in <paramref name="tenantId"/>. No document when the session row is
        /// gone, and none while a deletion runs, because its rows are then partly removed.
        /// </summary>
        public async Task<SessionExportBuild> BuildAsync(string tenantId, string sessionId, CancellationToken ct)
        {
            var manifest = await _manifests.BuildAsync(tenantId, sessionId, "session export",
                new DeletionActor { Type = "admin", Actor = ManifestActor }, new DeletionRetentionContext(), ct).ConfigureAwait(false);

            var sessionRow = manifest.Steps
                .Where(s => s.Class == DeletionStepClass.Final)
                .SelectMany(s => s.Rows)
                .FirstOrDefault(r => DeletionTombstoneTables.Resolve(r) == Constants.TableNames.Sessions);
            if (sessionRow == null)
                return new SessionExportBuild(null, BeingDeleted: false);
            if (SessionDeletionState.IsLocked(StringProp(sessionRow, "DeletionState")))
                return new SessionExportBuild(null, BeingDeleted: true);

            var keys = manifest.Steps
                .Where(s => s.Class == DeletionStepClass.Aggregate)
                .SelectMany(s => s.Decrements ?? new List<DeletionDecrementKey>());
            var inventory = await SoftwareInventoryRows.ReadAsync(_store, tenantId, keys, ct).ConfigureAwait(false);
            var config = await _configs.GetTenantConfigurationAsync(tenantId).ConfigureAwait(false);

            return new SessionExportBuild(new SessionExportDocument
            {
                ExportedAt = _clock(),
                TenantId = tenantId,
                SessionId = sessionId,
                TenantDomainName = config?.DomainName,
                Manifest = manifest,
                SoftwareInventory = inventory
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => TableEntityDumpConverter.MapEntityToDump(entry.Value))
                    .ToList(),
            }, BeingDeleted: false);
        }

        private static string? StringProp(DeletionRowDump row, string name) =>
            row.Props.TryGetValue(name, out var prop) && prop.Value.ValueKind == JsonValueKind.String
                ? prop.Value.GetString()
                : null;
    }
}

using System;
using System.Collections.Generic;

namespace AutopilotMonitor.Shared.Models
{
    public class SessionSearchFilter
    {
        // Basic (SessionSummary fields)
        public string? Status { get; set; }
        public string? SerialNumber { get; set; }

        // "2.0.1520" matches that version of any commit; with its "+commit" exactly that build.
        public string? AgentVersion { get; set; }
        public string? ImeAgentVersion { get; set; }

        // Prefix-match variants. When set, narrow the candidate set to rows whose
        // AgentVersion / ImeAgentVersion *starts with* the given string. Mutually
        // exclusive with the exact-match variants above (the exact match wins).
        // Use case: "all V2 agents" → AgentVersionPrefix = "2.0." matches every
        // build in the 2.0.x line in a single call instead of one call per build.
        public string? AgentVersionPrefix { get; set; }
        public string? ImeAgentVersionPrefix { get; set; }

        // From the start of the name ("Dell" finds "Dell Inc."), as given, in capitals or with a capital first letter.
        public string? DeviceName { get; set; }
        public string? Manufacturer { get; set; }
        public string? Model { get; set; }

        public string? OsBuild { get; set; }
        public string? EnrollmentType { get; set; }
        public bool? IsPreProvisioned { get; set; }
        public bool? IsHybridJoin { get; set; }
        public bool? IsSelfDeployingProfile { get; set; }
        public bool? IsCloudPc { get; set; }
        public string? GeoCountry { get; set; }
        public DateTime? StartedAfter { get; set; }
        public DateTime? StartedBefore { get; set; }

        // Reboot-count range. When set, narrow to sessions whose stored RebootCount is
        // within [RebootCountMin, RebootCountMax]. Use case: "machines with many reboots"
        // → RebootCountMin = 5. Sessions that predate the field lack the property and are
        // excluded by the >= bound (acceptable — they have no reboot data).
        public int? RebootCountMin { get; set; }
        public int? RebootCountMax { get; set; }

        // Active network connection type ("WiFi" or "Ethernet"). Exact match on the
        // stored ConnectionType column. Sessions that predate the projection lack the
        // property and are excluded (acceptable — they have no connection data).
        public string? ConnectionType { get; set; }

        // Autopilot group tag of the session (AutopilotGroupTag). Case-insensitive exact match,
        // applied after the scan — an OData eq could not ignore case, and Intune does not fix
        // the casing of a tag. Sessions without a recorded tag never match a set filter.
        public string? GroupTag { get; set; }

        // Host the device reported to (DeviceEndpoint), as the registration stored it. Exact
        // match on the host name, case ignored. Sessions without a recorded address never
        // match a set filter.
        public string? DeviceEndpoint { get; set; }

        // Free-text search (dashboard search box). Case-insensitive substring match,
        // applied server-side AFTER the OData scan, across the same field set the web
        // dashboard's client-side filter uses (device name, serial, manufacturer, model,
        // status, sessionId, geo, agent version, OS fields). Cannot be pushed to OData —
        // Azure Tables has no substring operator — so the scan path reads store pages
        // until it has pageSize matches (bounded rows per call).
        public string? Q { get; set; }

        // Dynamic device property filters (key = "eventType.propertyName", value = filter expression)
        // Examples: "tpm_status.specVersion" = "2.0", "hardware_spec.ramTotalGB" = ">=8"
        public Dictionary<string, string>? DeviceProperties { get; set; }

        public bool HasDeviceSnapshotFilters =>
            DeviceProperties != null && DeviceProperties.Count > 0;
    }
}

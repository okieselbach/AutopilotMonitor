using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Shared.Services
{
    /// <summary>
    /// Which peer benchmark group an enrollment belongs to, and the fixed window and minimum of
    /// each group. The rules never depend on how many organizations a group has today, so a
    /// group's figures keep their meaning as the platform grows.
    /// </summary>
    public static class PeerBenchmarkRules
    {
        /// <summary>Every figure about other organizations combines at least this many of them.</summary>
        public const int MinOtherOrganizations = 10;

        /// <summary>
        /// A group with fewer other organizations is small (<see cref="PeerBenchmarkGroupResult.SmallGroup"/>):
        /// its typical value can still shift as organizations join. The count itself never leaves the backend.
        /// </summary>
        public const int SmallGroupOrganizations = 20;

        /// <summary>
        /// Positions (<see cref="PeerBenchmarkMetric.BetterThanPct"/>) are reported in steps of this many percent.
        /// With n other organizations an exact share moves in steps of 100 / n, which would tell how many
        /// organizations a group has. 1 reports the exact share (one decimal) instead.
        /// </summary>
        public const int PositionStepPct = 5;

        /// <summary>Window of Entra-joined user-driven and pre-provisioning, the two large groups.</summary>
        public const int ShortWindowDays = 30;

        /// <summary>Window of every other group; also the longest window any group reads.</summary>
        public const int LongWindowDays = 60;

        /// <summary>
        /// The enrollment's group, or null for a virtual machine. A Cloud PC is its own group before
        /// any class: it reports the Hyper-V model, so the Cloud PC check runs before the VM check.
        /// The join type splits user-driven and pre-provisioning only; self-deploying and device
        /// preparation are Entra join only. A view-only organization
        /// (<see cref="TenantConfiguration.PeerBenchmarkViewOnly"/>) counts its virtual machines in their class.
        /// </summary>
        public static string? GroupOf(SessionSummary session, bool viewOnly = false)
        {
            if (session.IsCloudPc) return PeerBenchmarkGroups.CloudPc;
            if (!viewOnly && VirtualMachineDetection.IsVirtualMachine(session.Manufacturer, session.Model)) return null;

            switch (EnrollmentClasses.Of(session))
            {
                case EnrollmentClasses.WhiteGlove:
                    return session.IsHybridJoin ? PeerBenchmarkGroups.PreProvisioningHybrid : PeerBenchmarkGroups.PreProvisioning;
                case EnrollmentClasses.DevicePreparation:
                    return PeerBenchmarkGroups.DevicePreparation;
                case EnrollmentClasses.SelfDeploying:
                    return PeerBenchmarkGroups.SelfDeploying;
                default:
                    return session.IsHybridJoin ? PeerBenchmarkGroups.UserDrivenHybrid : PeerBenchmarkGroups.UserDriven;
            }
        }

        /// <summary>
        /// Window of the group in days: 30 for Entra-joined user-driven and pre-provisioning, 60 for every other
        /// group and for every group of a view-only organization.
        /// </summary>
        public static int WindowDaysOf(string group, bool viewOnly = false) => UsesShortWindow(group, viewOnly) ? ShortWindowDays : LongWindowDays;

        /// <summary>Succeeded enrollments an organization needs in the group's window: 20 with the 30-day window, 10 with the 60-day window.</summary>
        public static int MinEnrollmentsOf(string group, bool viewOnly = false) => UsesShortWindow(group, viewOnly) ? 20 : 10;

        private static bool UsesShortWindow(string group, bool viewOnly)
            => !viewOnly && (group == PeerBenchmarkGroups.UserDriven || group == PeerBenchmarkGroups.PreProvisioning);
    }
}

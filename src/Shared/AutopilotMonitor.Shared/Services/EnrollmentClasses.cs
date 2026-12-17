using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Shared.Services
{
    /// <summary>
    /// Enrollment class for fleet aggregation: classes are NEVER mixed in one aggregate (a
    /// WhiteGlove or WDP flow has a structurally different time profile than user-driven ESP).
    /// </summary>
    public static class EnrollmentClasses
    {
        public const string UserDriven = "user_driven";
        public const string WhiteGlove = "whiteglove";
        public const string SelfDeploying = "self_deploying";
        public const string DevicePreparation = "device_preparation";

        /// <summary>
        /// Precedence: WhiteGlove (both parts live in one session row) → Windows Device Preparation
        /// (EnrollmentType "v2", different phase machinery) → self-deploying profile → user-driven.
        /// </summary>
        public static string Of(SessionSummary session)
        {
            if (session.IsPreProvisioned) return WhiteGlove;
            if (session.EnrollmentType == "v2") return DevicePreparation;
            if (session.IsSelfDeployingProfile) return SelfDeploying;
            return UserDriven;
        }
    }
}

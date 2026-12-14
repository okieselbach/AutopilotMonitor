using System.Threading;
using System.Threading.Tasks;

namespace AutopilotMonitor.Functions.Services.Offboarding
{
    /// <summary>
    /// Decides whether the operator's retry may let an offboarding enumerate the tenant's
    /// sessions a second time after its first enumeration was cut off.
    /// </summary>
    public interface IOffboardingReEnumerationGate
    {
        /// <summary>
        /// Returns null when a second enumeration would see every deletion that is under way,
        /// otherwise the sentence the operator reads. Throws when the state cannot be read:
        /// an unknown state never passes.
        /// </summary>
        Task<string?> FindBlockerAsync(string tenantId, CancellationToken ct = default);
    }
}

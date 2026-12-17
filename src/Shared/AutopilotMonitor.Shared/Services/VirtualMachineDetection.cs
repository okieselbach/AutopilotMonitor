using System;

namespace AutopilotMonitor.Shared.Services
{
    /// <summary>
    /// Coarse virtual-machine detection from the Win32_ComputerSystem manufacturer and model. One
    /// rule for both sides: the agent reports <c>isVirtualMachine</c> for the rule engine's
    /// preconditions, the backend leaves virtual machines out of the peer benchmark.
    /// </summary>
    public static class VirtualMachineDetection
    {
        /// <summary>
        /// Conservative: false negatives are preferred over false positives. A misclassified
        /// physical box still gets a VM-skipped rule fired (status quo), a misclassified VM gets
        /// the rule skipped (the user-visible regression). The Microsoft Corporation case is the
        /// only ambiguous one: Surface devices share the manufacturer with Hyper-V VMs, so the
        /// model string disambiguates ("Virtual Machine" vs e.g. "Surface Laptop 5").
        ///
        /// A Cloud PC reports the Hyper-V model as well, so a caller that treats Cloud PCs apart
        /// checks its own Cloud PC signal before this one.
        /// </summary>
        public static bool IsVirtualMachine(string? manufacturer, string? model)
        {
            var mfr = manufacturer ?? string.Empty;
            var mdl = model ?? string.Empty;

            // Unambiguous VM manufacturers: none of these vendors ship physical hardware
            // where Win32_ComputerSystem.Manufacturer carries their name on the host.
            if (mfr.IndexOf("VMware",    StringComparison.OrdinalIgnoreCase) >= 0
             || mfr.IndexOf("Xen",       StringComparison.OrdinalIgnoreCase) >= 0
             || mfr.IndexOf("QEMU",      StringComparison.OrdinalIgnoreCase) >= 0
             || mfr.IndexOf("innotek",   StringComparison.OrdinalIgnoreCase) >= 0   // VirtualBox
             || mfr.IndexOf("Parallels", StringComparison.OrdinalIgnoreCase) >= 0
             || mfr.IndexOf("Red Hat",   StringComparison.OrdinalIgnoreCase) >= 0)  // KVM/QEMU
                return true;

            // "Microsoft Corporation" is shared between Hyper-V VMs (incl. Cloud PC, AVD)
            // and physical Surface devices. Hyper-V reports Model="Virtual Machine"; Surface
            // reports e.g. "Surface Laptop 5".
            if (mdl.IndexOf("Virtual Machine", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // Defensive: some hypervisors set the model string instead of manufacturer.
            if (mdl.IndexOf("VMware",     StringComparison.OrdinalIgnoreCase) >= 0
             || mdl.IndexOf("VirtualBox", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            return false;
        }
    }
}

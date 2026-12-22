namespace AutopilotMonitor.Functions.Helpers;

/// <summary>
/// Audit-log entity types written by more than one place; customers filter their audit log by these strings, so each
/// has one spelling.
/// </summary>
internal static class AuditEntityTypes
{
    /// <summary>A tenant member (TenantAdmins row), written in the member's tenant.</summary>
    public const string TenantAdmin = "TenantAdmin";

    /// <summary>An operator-granted delegation (DelegatedAdmins row), written in the managed tenant.</summary>
    public const string DelegatedAdmin = "DelegatedAdmin";

    /// <summary>Access through a tenant group, operator-run or self-service, written in each tenant of the group.</summary>
    public const string DelegatedGroupAccess = "DelegatedGroupAccess";

    /// <summary>An identity binding (D-122), written in the binding's home tenant.</summary>
    public const string AdminIdentityBinding = "AdminIdentityBinding";

    /// <summary>A block or kill on a device, by an operator or by the event limit; the audit list shows the latter by this type.</summary>
    public const string DeviceBlock = "DeviceBlock";
}

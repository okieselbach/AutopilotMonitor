using System;

namespace AutopilotMonitor.Functions.Services.Deletion
{
    /// <summary>
    /// The session is larger than the fixed amount of memory a caller that needs every row at once
    /// may use (export, copy, full preview). Deleting such a session is not affected: the cascade
    /// never holds all rows.
    /// </summary>
    public sealed class DeletionManifestTooLargeException : Exception
    {
        public DeletionManifestTooLargeException(string tenantId, string sessionId, long budgetBytes)
            : base($"Session {sessionId} of tenant {tenantId} does not fit into the {budgetBytes / (1024 * 1024)} MiB a complete in-memory snapshot may use.")
        {
        }
    }
}

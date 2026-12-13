"use client";

import { useEffect } from "react";
import { useAdminConfig } from "../../AdminConfigContext";
import { TenantManagementSection } from "../../components/TenantManagementSection";

export function SectionTenantManagement() {
  const {
    ensureTenantsLoaded,
    ensureAdminConfigLoaded,
    adminConfig,
    tenants,
    loadingTenants,
    fetchTenants,
    previewApproved,
    setPreviewApproved,
    notificationEmails,
    setNotificationEmails,
    setTenants,
    getAccessToken,
    setError,
    setSuccessMessage,
  } = useAdminConfig();

  useEffect(() => { ensureTenantsLoaded(); }, [ensureTenantsLoaded]);
  // The list marks the tenants the agent migration setting pins. A Global Reader never loads the
  // platform configuration and sees the list without that mark.
  useEffect(() => { ensureAdminConfigLoaded(); }, [ensureAdminConfigLoaded]);

  return (
    <TenantManagementSection
      tenants={tenants}
      loadingTenants={loadingTenants}
      fetchTenants={fetchTenants}
      previewApproved={previewApproved}
      setPreviewApproved={setPreviewApproved}
      notificationEmails={notificationEmails}
      setNotificationEmails={setNotificationEmails}
      migrateGlobalTarget={adminConfig ? adminConfig.agentMigrateApiBaseUrl ?? "" : null}
      migrateTenantOverridesJson={adminConfig ? adminConfig.agentMigrateTenantOverridesJson ?? "" : null}
      setTenants={setTenants}
      getAccessToken={getAccessToken}
      setError={setError}
      setSuccessMessage={setSuccessMessage}
    />
  );
}

"use client";

import { useEffect } from "react";
import { useAdminConfig } from "../../AdminConfigContext";
import { AdminConfigSettingsSection } from "../../components/AdminConfigSettingsSection";
import { AdminNotifications } from "../../AdminNotifications";

export function SectionGlobalSettings() {
  const {
    ensureAdminConfigLoaded,
    loadingConfig, savingConfig, adminConfig,
    globalRateLimit, setGlobalRateLimit,
    userRateLimit, setUserRateLimit,
    portalUserRateLimit, setPortalUserRateLimit,
    globalAdminRateLimit, setGlobalAdminRateLimit,
    platformStatsBlobSasUrl, setPlatformStatsBlobSasUrl,
    agentMigrateApiBaseUrl, setAgentMigrateApiBaseUrl,
    agentMigrateTenantOverridesJson, setAgentMigrateTenantOverridesJson,
    collectorIdleTimeoutMinutes, setCollectorIdleTimeoutMinutes,
    desktopDetectorNoCandidateTimeoutMinutes, setDesktopDetectorNoCandidateTimeoutMinutes,
    slaNotificationCooldownHours, setSlaNotificationCooldownHours,
    allowAgentDowngrade, setAllowAgentDowngrade,
    enforceClientAppBinding, setEnforceClientAppBinding,
    mcpClientRegistrationEnabled, setMcpClientRegistrationEnabled,
    modernDeploymentHarmlessEventIds, setModernDeploymentHarmlessEventIds,
    sessionDeletionKillSwitch, setSessionDeletionKillSwitch,
    autoApproveNewTenants, setAutoApproveNewTenants,
    selfServiceAppHomingEnabled, setSelfServiceAppHomingEnabled,
    peerBenchmarkVisibleToTenants, setPeerBenchmarkVisibleToTenants,
    imeMsiArchivingEnabled, setImeMsiArchivingEnabled,
    maxImeMsiDownloadSizeMB, setMaxImeMsiDownloadSizeMB,
    handleSaveAdminConfig,
  } = useAdminConfig();

  useEffect(() => { ensureAdminConfigLoaded(); }, [ensureAdminConfigLoaded]);

  return (
    <>
      <AdminNotifications />
      <AdminConfigSettingsSection
        loadingConfig={loadingConfig}
        savingConfig={savingConfig}
        adminConfig={adminConfig}
        globalRateLimit={globalRateLimit}
        setGlobalRateLimit={setGlobalRateLimit}
        userRateLimit={userRateLimit}
        setUserRateLimit={setUserRateLimit}
        portalUserRateLimit={portalUserRateLimit}
        setPortalUserRateLimit={setPortalUserRateLimit}
        globalAdminRateLimit={globalAdminRateLimit}
        setGlobalAdminRateLimit={setGlobalAdminRateLimit}
        platformStatsBlobSasUrl={platformStatsBlobSasUrl}
        setPlatformStatsBlobSasUrl={setPlatformStatsBlobSasUrl}
        agentMigrateApiBaseUrl={agentMigrateApiBaseUrl}
        setAgentMigrateApiBaseUrl={setAgentMigrateApiBaseUrl}
        agentMigrateTenantOverridesJson={agentMigrateTenantOverridesJson}
        setAgentMigrateTenantOverridesJson={setAgentMigrateTenantOverridesJson}
        collectorIdleTimeoutMinutes={collectorIdleTimeoutMinutes}
        setCollectorIdleTimeoutMinutes={setCollectorIdleTimeoutMinutes}
        desktopDetectorNoCandidateTimeoutMinutes={desktopDetectorNoCandidateTimeoutMinutes}
        setDesktopDetectorNoCandidateTimeoutMinutes={setDesktopDetectorNoCandidateTimeoutMinutes}
        slaNotificationCooldownHours={slaNotificationCooldownHours}
        setSlaNotificationCooldownHours={setSlaNotificationCooldownHours}
        allowAgentDowngrade={allowAgentDowngrade}
        setAllowAgentDowngrade={setAllowAgentDowngrade}
        enforceClientAppBinding={enforceClientAppBinding}
        setEnforceClientAppBinding={setEnforceClientAppBinding}
        mcpClientRegistrationEnabled={mcpClientRegistrationEnabled}
        setMcpClientRegistrationEnabled={setMcpClientRegistrationEnabled}
        modernDeploymentHarmlessEventIds={modernDeploymentHarmlessEventIds}
        setModernDeploymentHarmlessEventIds={setModernDeploymentHarmlessEventIds}
        sessionDeletionKillSwitch={sessionDeletionKillSwitch}
        setSessionDeletionKillSwitch={setSessionDeletionKillSwitch}
        autoApproveNewTenants={autoApproveNewTenants}
        setAutoApproveNewTenants={setAutoApproveNewTenants}
        selfServiceAppHomingEnabled={selfServiceAppHomingEnabled}
        setSelfServiceAppHomingEnabled={setSelfServiceAppHomingEnabled}
        peerBenchmarkVisibleToTenants={peerBenchmarkVisibleToTenants}
        setPeerBenchmarkVisibleToTenants={setPeerBenchmarkVisibleToTenants}
        imeMsiArchivingEnabled={imeMsiArchivingEnabled}
        setImeMsiArchivingEnabled={setImeMsiArchivingEnabled}
        maxImeMsiDownloadSizeMB={maxImeMsiDownloadSizeMB}
        setMaxImeMsiDownloadSizeMB={setMaxImeMsiDownloadSizeMB}
        onSave={handleSaveAdminConfig}
      />
    </>
  );
}

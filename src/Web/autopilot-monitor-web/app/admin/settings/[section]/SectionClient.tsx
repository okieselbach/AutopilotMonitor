"use client";

import { notFound } from "next/navigation";
import { type SettingsSectionId } from "../settingsNavSections";
import { SectionGlobalSettings } from "../sections/SectionGlobalSettings";
import { SectionGlobalUsers } from "../sections/SectionGlobalUsers";
import { SectionDiagnosticsLogPaths } from "../sections/SectionDiagnosticsLogPaths";
import { SectionMcpUsers } from "../sections/SectionMcpUsers";
import { SectionDelegatedAdmins } from "../sections/SectionDelegatedAdmins";
import { SectionTenantGroups } from "../sections/SectionTenantGroups";
import { SectionConfigReseed } from "../sections/SectionConfigReseed";
import { SectionUsagePlans } from "../sections/SectionUsagePlans";
import { SectionAlerts } from "../sections/SectionAlerts";
import { SectionEmailTemplates } from "../sections/SectionEmailTemplates";

const SECTION_COMPONENTS: Record<SettingsSectionId, React.ComponentType> = {
  "global": SectionGlobalSettings,
  "global-users": SectionGlobalUsers,
  "diagnostics-log-paths": SectionDiagnosticsLogPaths,
  "mcp-users": SectionMcpUsers,
  "delegated-admins": SectionDelegatedAdmins,
  "tenant-groups": SectionTenantGroups,
  "config-reseed": SectionConfigReseed,
  "usage-plans": SectionUsagePlans,
  "alerts": SectionAlerts,
  "email-templates": SectionEmailTemplates,
};

export function SectionClient({ section }: { section: string }) {
  const SectionContent = SECTION_COMPONENTS[section as SettingsSectionId];
  if (!SectionContent) notFound();
  return <SectionContent />;
}

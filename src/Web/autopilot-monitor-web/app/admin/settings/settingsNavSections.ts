export const SETTINGS_NAV_SECTIONS = [
  { id: "global", label: "Global Settings", description: "Global platform configuration" },
  { id: "global-users", label: "Global Users", description: "Grant, change and remove the Global Admin and Global Reader roles" },
  { id: "diagnostics-log-paths", label: "Diagnostics Log Paths", description: "Global diagnostics log path configuration" },
  { id: "config-reseed", label: "Config Reseed", description: "Fetch and reseed rules from GitHub" },
  { id: "usage-plans", label: "Usage Plans", description: "Define MCP usage plan tiers and limits" },
  { id: "mcp-users", label: "MCP Users", description: "Manage AI agent access via MCP" },
  { id: "delegated-admins", label: "Delegated Admins", description: "Grant cross-tenant read access (MSP mode)" },
  { id: "tenant-groups", label: "Tenant Groups", description: "Group tenants and assign delegated admins (MSP mode)" },
  { id: "alerts", label: "Alerts", description: "Configure ops event alert rules and notification providers" },
  { id: "email-templates", label: "Email Templates", description: "Preview, test and customize the welcome and farewell emails" },
] as const;

export type SettingsSectionId = (typeof SETTINGS_NAV_SECTIONS)[number]["id"];
